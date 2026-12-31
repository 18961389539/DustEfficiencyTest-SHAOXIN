using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Core.Storage;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;
using TestModeOption = DustEfficiencyTest.Core.Models.TestMode;

namespace DustEfficiencyTest.Wpf.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int ReconnectDelaySeconds = 2;
    private const int PersistenceBatchSize = 50;
    private const string SettingsAccessPassword = "123456";
    public const int MainHistoryMaxDisplayCount = 10;
    private readonly object _activityLogSync = new();

    private static readonly OxyColor[] CycleColors =
    {
        OxyColor.Parse("#00D4AA"),
        OxyColor.Parse("#58A6FF"),
        OxyColor.Parse("#FFA500"),
        OxyColor.Parse("#F85149"),
        OxyColor.Parse("#A371F7"),
        OxyColor.Parse("#3FB950"),
        OxyColor.Parse("#FF7B72"),
        OxyColor.Parse("#79C0FF"),
        OxyColor.Parse("#D2A8FF"),
        OxyColor.Parse("#56D364"),
        OxyColor.Parse("#E3B341"),
        OxyColor.Parse("#39D353"),
        OxyColor.Parse("#F778BA"),
        OxyColor.Parse("#A5D6FF"),
        OxyColor.Parse("#FFA657"),
        OxyColor.Parse("#C9D1D9")
    };

    private static readonly PlcDataType[] IntegerDataTypes =
    [
        PlcDataType.Int16,
        PlcDataType.UInt16,
        PlcDataType.Int32,
        PlcDataType.UInt32
    ];

    private static readonly int[] StandardScaleBaudRates = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200];

    private readonly DataAcquisitionService _acquisitionService;
    private readonly ITestDataRepository _repository;
    private readonly DataExportService _exportService;
    private readonly IScaleReader? _scaleReader;
    private readonly Func<IScaleReader> _scaleReaderFactory;
    private readonly IDialogService _dialogService;
    private readonly IDispatcherService _dispatcher;

    private readonly Dictionary<(int CycleNumber, ForceDirection Direction), LineSeries> _pressureSeriesByCycle = new();
    private readonly Dictionary<(int CycleNumber, ForceDirection Direction), LineSeries> _powerSeriesByCycle = new();
    private readonly List<Axis> _sharedPlotXAxes = new();
    private readonly Dictionary<PlotModel, LineAnnotation> _plotCursorAnnotations = new();

    private readonly List<MeasurementSample> _activeSamples = new();
    private readonly Dictionary<int, CycleEnergyCacheEntry> _energyCycleCache = new();
    private readonly List<int> _energyCycleOrder = new();
    private readonly List<MeasurementSample> _pendingDbBatch = new();
    private readonly object _persistenceSync = new();
    private readonly object _uiRefreshSync = new();
    private readonly Queue<MeasurementSample> _pendingDisplaySamples = new();
    private LiveReadingsEventArgs? _pendingLiveReadings;
    private int? _pendingTriggerValue;
    private bool _uiRefreshScheduled;
    private long _lastPlotInvalidateTick;
    private long _lastDiagnosticsRefreshTick;
    // 实时曲线重绘上限（10 fps）：20 ms 采样点仍全部进入曲线，但合并批量重绘并限频，
    // 避免多张图的 OxyPlot 渲染把 UI 线程压死。
    private const int LivePlotRefreshIntervalMs = 100;
    private readonly SemaphoreSlim _connectionLifecycleLock = new(1, 1);
    private Task _persistenceTail = Task.CompletedTask;
    private CancellationTokenSource? _autoConnectionCts;
    private Task _autoConnectionTask = Task.CompletedTask;

    private int? _activeDbSessionId;
    private int? _lastCompletedDbSessionId;
    private TestSessionSummary? _activeSessionSummary;
    private TestSessionSummary? _lastCompletedSessionSummary;
    private AcquisitionSettings? _savedSettings;
    private bool _isInitialized;
    private bool _suppressSimulatorAutoSwitch;
    private bool _suppressWeightPersistence;
    private bool _suppressWeightSourceUpdate;
    private bool _isSettingsDialogOpen;
    private bool _isSynchronizingPlotAxes;
    private bool _isDisposed;
    private int _displayResetVersion;
    private readonly RawSampleTraceRecorder _rawSampleRecorder = new();

    public PlotModel PressurePlotModel { get; }
    public PlotModel PowerPlotModel { get; }

    public const string PressurePlotKey = "Pressure";
    public const string PowerPlotKey = "Power";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPressurePlotExpanded))]
    [NotifyPropertyChangedFor(nameof(IsPowerPlotExpanded))]
    [NotifyPropertyChangedFor(nameof(IsAnyPlotExpanded))]
    private string? _expandedPlotKey;

    public bool IsPressurePlotExpanded => ExpandedPlotKey == PressurePlotKey;
    public bool IsPowerPlotExpanded => ExpandedPlotKey == PowerPlotKey;
    public bool IsAnyPlotExpanded => ExpandedPlotKey is not null;

    [RelayCommand]
    private void TogglePlotFill(string? plotKey)
    {
        if (string.IsNullOrEmpty(plotKey))
        {
            return;
        }

        ExpandedPlotKey = ExpandedPlotKey == plotKey ? null : plotKey;
    }

    public AddressChannelViewModel TriggerChannel { get; }
    public AddressChannelViewModel CycleCountChannel { get; }
    public AddressChannelViewModel DistanceChannel { get; }
    public AddressChannelViewModel PressureChannel { get; }
    public AddressChannelViewModel VoltageChannel { get; }
    public AddressChannelViewModel CurrentChannel { get; }
    public AddressChannelViewModel PowerChannel { get; }
    public AddressChannelViewModel StartPositionChannel { get; }
    public AddressChannelViewModel EndPositionChannel { get; }
    public AddressChannelViewModel ForceDirectionChannel { get; }
    public AddressChannelViewModel AshSpreadStartChannel { get; }
    public AddressChannelViewModel AshSpreadEndChannel { get; }
    public AddressChannelViewModel AshPressStartChannel { get; }
    public AddressChannelViewModel AshPressEndChannel { get; }
    public AddressChannelViewModel AshSpreadCountChannel { get; }
    public AddressChannelViewModel AshPressCountChannel { get; }

    public IReadOnlyList<XinjePlcSeries> PlcSeriesOptions { get; } = Enum.GetValues<XinjePlcSeries>();
    public IReadOnlyList<ByteOrder32> ByteOrderOptions { get; } = Enum.GetValues<ByteOrder32>();
    public IReadOnlyList<int> PositionDecimalPlaceOptions { get; } =
        Enumerable.Range(AcquisitionLimits.PositionDecimalPlacesMin, AcquisitionLimits.PositionDecimalPlacesMax - AcquisitionLimits.PositionDecimalPlacesMin + 1).ToArray();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LatestDistanceText))]
    [NotifyPropertyChangedFor(nameof(LatestStartPositionText))]
    [NotifyPropertyChangedFor(nameof(LatestEndPositionText))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    [NotifyPropertyChangedFor(nameof(ChartHoverSummaryText))]
    private int _positionDecimalPlaces = AcquisitionLimits.PositionDecimalPlacesMin;

    // 位置尖峰阈值不在设置界面暴露，但需随配置导入/导出与保存原样保留（默认 150 mm）。
    private double _positionSpikeThresholdMm = AcquisitionLimits.PositionSpikeThresholdMmDefault;

    public string LatestDistanceText => PositionValueFormat.Format(LatestDistance, PositionDecimalPlaces);
    public string LatestStartPositionText => PositionValueFormat.Format(LatestStartPosition, PositionDecimalPlaces);
    public string LatestEndPositionText => PositionValueFormat.Format(LatestEndPosition, PositionDecimalPlaces);

    [ObservableProperty]
    private int _ashSpreadDecimalPlaces = AcquisitionLimits.PositionDecimalPlacesMin;

    [ObservableProperty]
    private int _ashPressDecimalPlaces = AcquisitionLimits.PositionDecimalPlacesMin;

    partial void OnPositionDecimalPlacesChanged(int value)
    {
        var places = PositionValueFormat.ClampDecimalPlaces(value);
        DistanceChannel.SetPositionDecimalPlaces(places);
        StartPositionChannel.SetPositionDecimalPlaces(places);
        EndPositionChannel.SetPositionDecimalPlaces(places);
        RefreshSettingsEditorState();
    }

    partial void OnAshSpreadDecimalPlacesChanged(int value)
    {
        var places = PositionValueFormat.ClampDecimalPlaces(value);
        AshSpreadStartChannel.SetPositionDecimalPlaces(places);
        AshSpreadEndChannel.SetPositionDecimalPlaces(places);
        RefreshSettingsEditorState();
    }

    partial void OnAshPressDecimalPlacesChanged(int value)
    {
        var places = PositionValueFormat.ClampDecimalPlaces(value);
        AshPressStartChannel.SetPositionDecimalPlaces(places);
        AshPressEndChannel.SetPositionDecimalPlaces(places);
        RefreshSettingsEditorState();
    }
    public IReadOnlyList<string> HistoryDateFilterOptions { get; } = ["全部日期", "今天", "最近 7 天", "最近 30 天"];
    public IReadOnlyList<string> HistorySortOptions { get; } = ["最新优先", "最早优先"];
    public IReadOnlyList<string> ActivityLogFilterOptions { get; } = ["全部", "信息", "警告", "错误"];

    public ObservableCollection<MeasurementSample> RecentSamples { get; } = new();
    public ObservableCollection<TestSessionSummary> HistorySessions { get; } = new();
    public ObservableCollection<TestSessionSummary> VisibleHistorySessions { get; } = new();
    public ObservableCollection<ActivityLogEntry> ActivityLogs { get; } = new();
    public ObservableCollection<ActivityLogEntry> VisibleActivityLogs { get; } = new();
    public ObservableCollection<EvaluationTrialItem> EvaluationTrials { get; } = new();
    public ObservableCollection<string> AvailableScalePorts { get; } = new();
    public ObservableCollection<int> ScaleBaudRateOptions { get; } = new(StandardScaleBaudRates);
    public event EventHandler? SettingsSavedAndCloseRequested;
    public event EventHandler? HistoryChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionTargetText))]
    private string _ipAddress = "192.168.6.6";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionTargetText))]
    private int _port = 502;

    [ObservableProperty]
    private byte _slaveId = 1;

    [ObservableProperty]
    private XinjePlcSeries _selectedPlcSeries = XinjePlcSeries.XD_XL;

    [ObservableProperty]
    private ByteOrder32 _selectedByteOrder = ByteOrder32.CDAB;

    /// <summary>
    /// 实际采样间隔固定为 20 ms（100 ms 表格网格由 20 ms 原始流插值，单轮 1300 ms），不再作为可配置项；
    /// 仅保留只读属性供界面状态栏/历史记录展示，避免误导用户以为可以调整读取节奏。
    /// </summary>
    public int SampleIntervalMs => DataAcquisitionService.FixedSampleIntervalMs;

    [ObservableProperty]
    private TestMode _testMode = TestMode.Carpet;

    [ObservableProperty]
    private float _brushWidthMillimeters = 280f;

    [ObservableProperty]
    private float _creviceLengthMeters = 1f;

    [ObservableProperty]
    private string _scalePortName = "COM2";

    [ObservableProperty]
    private int _scaleBaudRate = 9600;

    [ObservableProperty]
    private int _scaleCaptureMilliseconds = 500;

    [ObservableProperty]
    private string _reportOutputDirectory = ReportOutputDefaults.DefaultDirectory;

    [ObservableProperty]
    private string _reportTemplateFileName = "Report.xlsx";

    [ObservableProperty]
    private bool _openReportAfterExport = true;

    [ObservableProperty]
    private string _reportCompanyNameChinese = "苏州布拉捷有限公司";

    [ObservableProperty]
    private string _reportCompanyNameEnglish = "Suzhou BLG Co.,Ltd";

    [ObservableProperty]
    private string _reportProductNumber = "—";

    [ObservableProperty]
    private string _reportProductName = string.Empty;

    [ObservableProperty]
    private string _reportOperator = "OP001";

    [ObservableProperty]
    private string _reportTestNumberChinese = string.Empty;

    [ObservableProperty]
    private string _reportTestNumberEnglish = string.Empty;

    [ObservableProperty]
    private string _reportDepartmentChinese = "实验室";

    [ObservableProperty]
    private string _reportDepartmentEnglish = "Laboratory";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SimTriggerOnCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimTriggerOffCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimNextCycleCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunAutoSimulationCommand))]
    [NotifyPropertyChangedFor(nameof(ConnectionModeText))]
    [NotifyPropertyChangedFor(nameof(ConnectionTargetText))]
    private bool _useSimulator;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SimTriggerOnCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimTriggerOffCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimNextCycleCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunAutoSimulationCommand))]
    [NotifyPropertyChangedFor(nameof(IsChartEmpty))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    [NotifyPropertyChangedFor(nameof(IsChartHoverVisible))]
    private AcquisitionState _acquisitionState = AcquisitionState.Disconnected;

    [ObservableProperty]
    private int _currentTriggerValue;

    [ObservableProperty]
    private int _currentCycleNumber;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChartEmpty))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    [NotifyPropertyChangedFor(nameof(IsChartHoverVisible))]
    private int _activeCurveCount;

    [ObservableProperty]
    private int _simulatorCycleCount = 1;

    [ObservableProperty]
    private int _targetCycleCount;

    [ObservableProperty]
    private int _completedCycleCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LatestDistanceText))]
    private double _latestDistance;

    [ObservableProperty]
    private float _latestPressure;

    [ObservableProperty]
    private float _latestVoltage;

    [ObservableProperty]
    private float _latestCurrent;

    [ObservableProperty]
    private float _latestPower;

    [ObservableProperty]
    private float _latestScaleWeight;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastDataTimeText))]
    private DateTime? _lastDataReceivedAt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReconnectPending))]
    [NotifyPropertyChangedFor(nameof(ReconnectCountdownText))]
    private int _reconnectCountdownSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveDustWeight))]
    [NotifyPropertyChangedFor(nameof(DustAbilityPercent))]
    [NotifyPropertyChangedFor(nameof(InitialDustWeight))]
    [NotifyPropertyChangedFor(nameof(FinalDustWeight))]
    private float _dustWeight;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveDustWeight))]
    [NotifyPropertyChangedFor(nameof(DustAbilityPercent))]
    [NotifyPropertyChangedFor(nameof(InitialDustWeight))]
    [NotifyPropertyChangedFor(nameof(FinalDustWeight))]
    private float _binEmptyWeight;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveDustWeight))]
    [NotifyPropertyChangedFor(nameof(DustAbilityPercent))]
    [NotifyPropertyChangedFor(nameof(InitialDustWeight))]
    [NotifyPropertyChangedFor(nameof(FinalDustWeight))]
    private float _binAfterWeight;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnitEnergyConsumptionResultText))]
    private float _unitEnergyConsumption;

    [ObservableProperty]
    private string _scaleConnectionStatusText = "串口电子秤未连接";

    [ObservableProperty]
    private string _availableScalePortsSummary = "尚未检测可用串口；打开设置页或点击“刷新”即可检测。";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScaleProbeButtonText))]
    [NotifyCanExecuteChangedFor(nameof(TestScaleConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAndApplyConfigCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAndApplyAndCloseCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestSettingsConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestSettingsReadOnceCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestChannelReadCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreDefaultAddressesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportSettingsProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportSettingsProfileCommand))]
    private bool _isRunningScaleProbe;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScaleProbeFailed))]
    private bool _scaleProbeHasResult;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScaleProbeFailed))]
    private bool _scaleProbeSucceeded;

    [ObservableProperty]
    private string _scaleProbeMessage = "可用此页当前串口参数测试电子秤连接并读取一次重量；不会保存配置，也不会断开主界面的电子秤连接。";

    public bool ScaleProbeFailed => ScaleProbeHasResult && !ScaleProbeSucceeded;

    public string ScaleProbeButtonText => IsRunningScaleProbe ? "测试中…" : "测试电子秤读取";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CommunicationTabHasErrors))]
    [NotifyPropertyChangedFor(nameof(CommunicationErrorBadgeText))]
    private int _communicationErrorCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlcAddressTabHasErrors))]
    [NotifyPropertyChangedFor(nameof(PlcAddressErrorBadgeText))]
    private int _plcAddressErrorCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScaleAndReportTabHasErrors))]
    [NotifyPropertyChangedFor(nameof(ScaleAndReportErrorBadgeText))]
    private int _scaleAndReportErrorCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReportInfoTabHasErrors))]
    [NotifyPropertyChangedFor(nameof(ReportInfoErrorBadgeText))]
    private int _reportInfoErrorCount;

    public bool CommunicationTabHasErrors => CommunicationErrorCount > 0;
    public string CommunicationErrorBadgeText => CommunicationErrorCount.ToString();

    public bool PlcAddressTabHasErrors => PlcAddressErrorCount > 0;
    public string PlcAddressErrorBadgeText => PlcAddressErrorCount.ToString();

    public bool ScaleAndReportTabHasErrors => ScaleAndReportErrorCount > 0;
    public string ScaleAndReportErrorBadgeText => ScaleAndReportErrorCount.ToString();

    public bool ReportInfoTabHasErrors => ReportInfoErrorCount > 0;
    public string ReportInfoErrorBadgeText => ReportInfoErrorCount.ToString();

    [ObservableProperty]
    private DateTime? _lastScaleDataReceivedAt;

    public bool IsCarpetMode
    {
        get => TestMode == TestModeOption.Carpet;
        set
        {
            if (value)
            {
                TestMode = TestModeOption.Carpet;
            }
        }
    }

    public bool IsHardFloorMode
    {
        get => TestMode == TestModeOption.HardFloor;
        set
        {
            if (value)
            {
                TestMode = TestModeOption.HardFloor;
            }
        }
    }

    public bool IsFloorCreviceMode
    {
        get => TestMode == TestModeOption.FloorCrevice;
        set
        {
            if (value)
            {
                TestMode = TestModeOption.FloorCrevice;
            }
        }
    }

    public bool ShowRecommendedDustWeight => TestMode is TestModeOption.Carpet or TestModeOption.HardFloor;

    public string TestModeDisplayName => TestMode switch
    {
        TestModeOption.HardFloor => "硬地板模式",
        TestModeOption.FloorCrevice => "地板缝模式",
        _ => "地毯模式"
    };

    public string WeighStep1Label => TestMode switch
    {
        TestModeOption.FloorCrevice => "板条净重",
        TestModeOption.HardFloor => "撒布灰尘重",
        _ => "灰尘净重"
    };

    public string WeighStep2Label => TestMode switch
    {
        TestModeOption.FloorCrevice => "板条和灰总重",
        TestModeOption.HardFloor => "干布净重",
        _ => "尘桶净重"
    };

    public string WeighStep3Label => TestMode switch
    {
        TestModeOption.FloorCrevice => "吸灰后板条重量",
        TestModeOption.HardFloor => "擦拭后干布重",
        _ => "尘桶吸灰后"
    };

    public string WeighStep1ToolTip => $"可直接手工输入{WeighStep1Label}";
    public string WeighStep2ToolTip => $"可直接手工输入{WeighStep2Label}";
    public string WeighStep3ToolTip => $"可直接手工输入{WeighStep3Label}";
    public string InitialDustLabel => TestMode == TestModeOption.FloorCrevice ? "初始灰尘" : "撒灰重量";
    public float CalculatedDustWeight =>
        DustCleaningCalculator.CalculateRecommendedDustWeight(TestMode, BrushWidthMillimeters, CreviceLengthMeters);

    private DustCleaningResult DustCalculation => DustCleaningCalculator.Calculate(
        TestMode,
        DustWeight,
        BinEmptyWeight,
        BinAfterWeight,
        BrushWidthMillimeters,
        CreviceLengthMeters);

    public float InitialDustWeight => DustCalculation.InitialDustWeight;
    public float FinalDustWeight => DustCalculation.FinalDustWeight;
    public float EffectiveDustWeight => DustCalculation.EffectiveDustWeight;
    public float DustAbilityPercent => DustCalculation.DustAbilityPercent;

    public string StandardComplianceNotice
    {
        get
        {
            var notices = new List<string>();
            if (!string.IsNullOrWhiteSpace(DustCalculation.ValidationWarning))
            {
                notices.Add(DustCalculation.ValidationWarning!);
            }

            if (TestMode == TestModeOption.FloorCrevice &&
                IsDustWeightStepComplete &&
                IsBinEmptyWeightStepComplete &&
                InitialDustWeight > 0f)
            {
                var (density, valid) = DustCleaningCalculator.EvaluateFloorCreviceDustDensity(
                    InitialDustWeight,
                    CreviceLengthMeters);
                if (!valid)
                {
                    var (minG, maxG) = DustCleaningCalculator.GetFloorCreviceDustRange(CreviceLengthMeters);
                    notices.Add($"缝隙线密度 {density:F4} g/mm 超出标准 0.0290～0.0340（建议 {minG:F2}～{maxG:F2} g）");
                }
            }

            if (MeasuredSpeedMetersPerSecond is double speed &&
                !CarpetCleaningEnergyCalculator.IsWithinStandardSpeedTolerance(speed))
            {
                notices.Add($"实测运行速度 {speed:F2} m/s 偏离标准 0.50±0.02 m/s");
            }

            return string.Join("；", notices);
        }
    }

    public bool HasStandardComplianceNotice => StandardComplianceNotice.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StandardComplianceNotice))]
    [NotifyPropertyChangedFor(nameof(HasStandardComplianceNotice))]
    private double? _measuredSpeedMetersPerSecond;

    public MultiTrialEvaluationResult MultiTrialEvaluation =>
        StandardMultiTrialEvaluator.Evaluate(
            TestMode,
            EvaluationTrials.Select(t => (double)t.DustAbilityPercent).ToList());

    public bool HasEvaluationTrials => EvaluationTrials.Count > 0;
    public string MultiTrialStatusBadge => MultiTrialEvaluation.IsComplete
        ? "评定完成"
        : MultiTrialEvaluation.RequiresAdditionalTrials
            ? "需加测"
            : "进行中";
    public bool IsDustWeightStepComplete => DustWeight > 0f;
    public bool IsBinEmptyWeightStepComplete => BinEmptyWeight > 0f;
    public bool IsBinAfterWeightStepComplete => BinAfterWeight > 0f;
    public bool IsWeighingComplete =>
        IsDustWeightStepComplete &&
        IsBinEmptyWeightStepComplete &&
        IsBinAfterWeightStepComplete;

    private bool _isReadingScaleWeight;

    /// <summary>正在从电子秤读取重量；读取期间禁用三个读取入口，防止连续点击造成重复读取。</summary>
    public bool IsReadingScaleWeight
    {
        get => _isReadingScaleWeight;
        private set
        {
            if (_isReadingScaleWeight == value)
            {
                return;
            }

            _isReadingScaleWeight = value;
            OnPropertyChanged();
            WeighDustCommand.NotifyCanExecuteChanged();
            WeighBinEmptyCommand.NotifyCanExecuteChanged();
            WeighBinAfterCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanStartScaleWeightReading() => !IsReadingScaleWeight;
    public bool IsDustWeightStepCurrent => !IsDustWeightStepComplete;
    public bool IsBinEmptyWeightStepCurrent =>
        IsDustWeightStepComplete && !IsBinEmptyWeightStepComplete;
    public bool IsBinAfterWeightStepCurrent =>
        IsDustWeightStepComplete &&
        IsBinEmptyWeightStepComplete &&
        !IsBinAfterWeightStepComplete;
    public int CompletedWeighingStepCount =>
        (IsDustWeightStepComplete ? 1 : 0) +
        (IsBinEmptyWeightStepComplete ? 1 : 0) +
        (IsBinAfterWeightStepComplete ? 1 : 0);
    public string WeighingProgressText => $"{CompletedWeighingStepCount}/3 已完成";
    public string DustWeightStepSymbol => IsDustWeightStepComplete ? "✓" : "1";
    public string BinEmptyWeightStepSymbol => IsBinEmptyWeightStepComplete ? "✓" : "2";
    public string BinAfterWeightStepSymbol => IsBinAfterWeightStepComplete ? "✓" : "3";
    public string DustWeightResultText => IsDustWeightStepComplete
        ? InitialDustWeight.ToString("F2")
        : "—";
    public string EffectiveDustWeightResultText =>
        TestMode == TestModeOption.HardFloor
            ? (IsWeighingComplete ? EffectiveDustWeight.ToString("F2") : "—")
            : (IsBinEmptyWeightStepComplete && IsBinAfterWeightStepComplete
                ? EffectiveDustWeight.ToString("F2")
                : "—");
    public string DustAbilityPercentResultText => IsWeighingComplete
        ? DustAbilityPercent.ToString("F2")
        : "—";
    public string UnitEnergyConsumptionResultText => UnitEnergyConsumption > 0f
        ? UnitEnergyConsumption.ToString("F2")
        : "—";
    public string IpAddressValidationMessage => string.IsNullOrWhiteSpace(IpAddress)
        ? "请输入 PLC IP 地址，例如 192.168.6.6。"
        : IPAddress.TryParse(IpAddress.Trim(), out _)
            ? string.Empty
            : "IP 地址格式不正确，请输入有效的 IPv4 或 IPv6 地址。";
    public string PortValidationMessage =>
        Port >= AcquisitionLimits.PortMin && Port <= AcquisitionLimits.PortMax
            ? string.Empty
            : $"端口必须在 {AcquisitionLimits.PortMin:0}～{AcquisitionLimits.PortMax:0} 之间；Modbus TCP 通常使用 502。";
    public string SlaveIdValidationMessage =>
        SlaveId >= AcquisitionLimits.SlaveIdMin && SlaveId <= AcquisitionLimits.SlaveIdMax
            ? string.Empty
            : $"从站号必须在 {AcquisitionLimits.SlaveIdMin:0}～{AcquisitionLimits.SlaveIdMax:0} 之间；通常使用 1。";
    public string BrushWidthValidationMessage =>
        BrushWidthMillimeters > (float)AcquisitionLimits.BrushWidthMillimetersMin &&
        BrushWidthMillimeters <= (float)AcquisitionLimits.BrushWidthMillimetersMax
            ? string.Empty
            : $"实际地刷宽度必须大于 {AcquisitionLimits.BrushWidthMillimetersMin:0} mm 且不超过 {AcquisitionLimits.BrushWidthMillimetersMax:0} mm。";
    public string CreviceLengthValidationMessage =>
        CreviceLengthMeters > (float)AcquisitionLimits.CreviceLengthMetersMin &&
        CreviceLengthMeters <= (float)AcquisitionLimits.CreviceLengthMetersMax
            ? string.Empty
            : $"实际地板缝长度必须大于 {AcquisitionLimits.CreviceLengthMetersMin:0} m 且不超过 {AcquisitionLimits.CreviceLengthMetersMax:0} m。";
    public string ScaleBaudRateValidationMessage =>
        ScaleBaudRate >= AcquisitionLimits.ScaleBaudRateMin && ScaleBaudRate <= AcquisitionLimits.ScaleBaudRateMax
            ? string.Empty
            : $"电子秤波特率必须在 {AcquisitionLimits.ScaleBaudRateMin:0}～{AcquisitionLimits.ScaleBaudRateMax:0} 之间，并与设备设置保持一致。";
    public string ScaleCaptureValidationMessage =>
        ScaleCaptureMilliseconds >= AcquisitionLimits.ScaleCaptureMillisecondsMin &&
        ScaleCaptureMilliseconds <= AcquisitionLimits.ScaleCaptureMillisecondsMax
            ? string.Empty
            : $"单次读取超时必须在 {AcquisitionLimits.ScaleCaptureMillisecondsMin:0}～{AcquisitionLimits.ScaleCaptureMillisecondsMax:0} ms 之间。";
    public string ReportOutputValidationMessage => string.IsNullOrWhiteSpace(ReportOutputDirectory)
        ? "请填写报表输出目录；默认为桌面，也可使用相对路径（以程序目录为基准）。"
        : string.Empty;
    public string ReportTemplateValidationMessage
    {
        get
        {
            var template = ReportTemplateFileName?.Trim() ?? string.Empty;
            if (template.Length == 0)
            {
                return "请填写 Excel 模板文件名或绝对路径，例如 Report.xlsx。";
            }

            if (!string.Equals(Path.GetExtension(template), ".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                return "报表模板必须是 .xlsx 文件，例如 Report.xlsx。";
            }

            return HasResolvableReportTemplate(template)
                ? string.Empty
                : $"未找到报表模板文件：{template}。请检查文件名或路径，或点击“浏览…”重新选择。";
        }
    }

    private bool HasResolvableReportTemplate(string template)
    {
        if (Path.IsPathRooted(template))
        {
            return File.Exists(template);
        }

        if (string.Equals(template, "Report.xlsx", StringComparison.OrdinalIgnoreCase))
        {
            // 默认模板名会回退到程序内嵌的报表模板，不要求磁盘上存在文件。
            return true;
        }

        return File.Exists(Path.Combine(ResolveReportOutputDirectory(), template)) ||
               File.Exists(Path.Combine(AppContext.BaseDirectory, template)) ||
               File.Exists(Path.Combine(AppContext.BaseDirectory, "Templates", template));
    }

    public string ReportCompanyNameChineseValidationMessage =>
        ValidateReportText(ReportCompanyNameChinese, "中文公司名称", required: true, 80);
    public string ReportCompanyNameEnglishValidationMessage =>
        ValidateReportText(ReportCompanyNameEnglish, "英文公司名称", required: true, 120);
    public string ReportProductNumberValidationMessage =>
        ValidateReportText(ReportProductNumber, "产品编号", required: false, 60);
    public string ReportProductNameValidationMessage =>
        ValidateReportText(ReportProductName, "产品名称", required: false, 80);
    public string ReportOperatorValidationMessage =>
        ValidateReportText(ReportOperator, "作业员（测试员）", required: false, 40);
    public string ReportTestNumberChineseValidationMessage =>
        ValidateReportText(ReportTestNumberChinese, "中文测试编号", required: false, 60);
    public string ReportTestNumberEnglishValidationMessage =>
        ValidateReportText(ReportTestNumberEnglish, "英文测试编号", required: false, 60);
    public string ReportDepartmentChineseValidationMessage =>
        ValidateReportText(ReportDepartmentChinese, "中文测试部门", required: false, 40);
    public string ReportDepartmentEnglishValidationMessage =>
        ValidateReportText(ReportDepartmentEnglish, "英文测试部门", required: false, 40);

    private static string ValidateReportText(string? value, string label, bool required, int maxLength)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return required ? $"请填写{label}。" : string.Empty;
        }

        if (text.Contains('\r') || text.Contains('\n'))
        {
            return $"{label}不能包含换行符。";
        }

        return text.Length > maxLength
            ? $"{label}不能超过 {maxLength} 个字符。"
            : string.Empty;
    }

    public bool HasIpAddressValidationError => IpAddressValidationMessage.Length > 0;
    public bool HasPortValidationError => PortValidationMessage.Length > 0;
    public bool HasSlaveIdValidationError => SlaveIdValidationMessage.Length > 0;
    public bool HasBrushWidthValidationError => BrushWidthValidationMessage.Length > 0;
    public bool HasCreviceLengthValidationError => CreviceLengthValidationMessage.Length > 0;
    public bool HasScaleBaudRateValidationError => ScaleBaudRateValidationMessage.Length > 0;
    public bool HasScaleCaptureValidationError => ScaleCaptureValidationMessage.Length > 0;
    public bool HasReportOutputValidationError => ReportOutputValidationMessage.Length > 0;
    public bool HasReportTemplateValidationError => ReportTemplateValidationMessage.Length > 0;
    public bool HasReportCompanyNameChineseValidationError => ReportCompanyNameChineseValidationMessage.Length > 0;
    public bool HasReportCompanyNameEnglishValidationError => ReportCompanyNameEnglishValidationMessage.Length > 0;
    public bool HasReportProductNumberValidationError => ReportProductNumberValidationMessage.Length > 0;
    public bool HasReportProductNameValidationError => ReportProductNameValidationMessage.Length > 0;
    public bool HasReportOperatorValidationError => ReportOperatorValidationMessage.Length > 0;
    public bool HasReportTestNumberChineseValidationError => ReportTestNumberChineseValidationMessage.Length > 0;
    public bool HasReportTestNumberEnglishValidationError => ReportTestNumberEnglishValidationMessage.Length > 0;
    public bool HasReportDepartmentChineseValidationError => ReportDepartmentChineseValidationMessage.Length > 0;
    public bool HasReportDepartmentEnglishValidationError => ReportDepartmentEnglishValidationMessage.Length > 0;
    public bool IsSettingsConfigurationValid => SettingsValidationErrorCount == 0;
    public bool HasSettingsValidationErrors => SettingsValidationErrorCount > 0;
    public string SettingsValidationSummary => IsSettingsConfigurationValid
        ? "配置有效，可以保存"
        : $"{SettingsValidationErrorCount} 项配置错误，请先修正";
    public string SettingsDirtyStatusText => IsSettingsDirty
        ? "有未保存修改"
        : "已保存，无待应用修改";
    public string SaveAndApplyButtonText => IsSavingSettings
        ? "保存中..."
        : "保存并应用 (Ctrl+S)";
    public bool SettingsProbeFailed => SettingsProbeHasResult && !SettingsProbeSucceeded;
    public string ConnectionModeText => UseSimulator ? "仿真 PLC" : "真实 PLC";
    public string ConnectionTargetText => UseSimulator ? "内置模拟器" : $"{IpAddress}:{Port}";
    public string LastDataTimeText => LastDataReceivedAt is { } timestamp
        ? timestamp.ToString("MM-dd HH:mm:ss")
        : "暂无数据";
    public bool IsReconnectPending => ReconnectCountdownSeconds > 0;
    public string ReconnectCountdownText => IsReconnectPending
        ? $"{ReconnectCountdownSeconds} 秒后重连"
        : string.Empty;
    public bool IsChartEmpty => ActiveCurveCount == 0;
    public string ChartEmptyStateTitle => AcquisitionState switch
    {
        AcquisitionState.Error => "等待 PLC 恢复连接",
        AcquisitionState.Disconnected or AcquisitionState.Connecting => "等待 PLC 连接",
        AcquisitionState.Acquiring => "等待有效采样点（距离 > 0 且在起止位置内）",
        _ when CollectedSampleCount > 0 && CurrentSessionTitle.Contains("历史", StringComparison.Ordinal) =>
            "该记录没有有效区间数据",
        _ => "等待 PLC 触发"
    };
    public string ChartEmptyStateDetail => AcquisitionState switch
    {
        AcquisitionState.Error => "通讯恢复后将自动重连并继续监听",
        AcquisitionState.Disconnected or AcquisitionState.Connecting => "连接成功后自动开始监听触发信号",
        AcquisitionState.Acquiring => "当前仅绘制有效区间内的采样点",
        _ => "触发后将同时绘制压力和功率曲线"
    };
    public bool IsChartHoverVisible => ChartHoverSample is not null && !IsChartEmpty;
    public string ChartHoverSummaryText => ChartHoverSample is { } sample
        ? $"第 {sample.CycleNumber} 次{(sample.ForceDirection == ForceDirection.Unknown ? string.Empty : $" · {sample.ForceDirectionText}")}  ·  距离 {PositionValueFormat.Format(sample.Distance, PositionDecimalPlaces)} mm  ·  压力 {sample.Pressure:F2} N  ·  电压 {sample.Voltage:F2} V  ·  电流 {sample.Current:F2} A  ·  功率 {sample.Power:F2} W"
        : string.Empty;
    public bool HasSelectedHistorySelection => SelectedHistorySession is not null;
    public bool HasNoVisibleHistorySessions => VisibleHistorySessions.Count == 0;
    public string HistoryResultCountText =>
        $"{VisibleHistorySessions.Count}/{Math.Min(HistorySessions.Count, MainHistoryMaxDisplayCount)} 条";
    public bool HasMoreHistoryThanMainLimit => HistorySessions.Count > MainHistoryMaxDisplayCount;
    public string MainHistoryLimitHintText =>
        $"主页仅显示最近 {MainHistoryMaxDisplayCount} 条记录（当前共 {HistorySessions.Count} 条），点击“全部历史数据”查看完整列表。";
    public string HistoryRefreshButtonText => IsRefreshingHistory ? "刷新中..." : "刷新记录";
    public string ActivityLogResultCountText => $"{VisibleActivityLogs.Count}/{ActivityLogs.Count} 条";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    [NotifyPropertyChangedFor(nameof(LatestStartPositionText))]
    private double _latestStartPosition;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    [NotifyPropertyChangedFor(nameof(LatestEndPositionText))]
    private double _latestEndPosition;

    [ObservableProperty]
    private bool _latestInPositionRange;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChartEmpty))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    [NotifyCanExecuteChangedFor(nameof(ExportExcelCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportPdfCommand))]
    private int _collectedSampleCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    private string _currentSessionTitle = "暂无测试数据";

    [ObservableProperty]
    private string _statusMessage = "正在初始化并自动连接 PLC...";

    [ObservableProperty]
    private UiMessageSeverity _statusSeverity = UiMessageSeverity.Info;

    [ObservableProperty]
    private DateTime _statusMessageTimestamp = DateTime.Now;

    [ObservableProperty]
    private bool _isSimulationToolsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsDirtyStatusText))]
    private bool _isSettingsDirty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsValidationSummary))]
    [NotifyPropertyChangedFor(nameof(IsSettingsConfigurationValid))]
    [NotifyPropertyChangedFor(nameof(HasSettingsValidationErrors))]
    [NotifyCanExecuteChangedFor(nameof(ExportSettingsProfileCommand))]
    private int _settingsValidationErrorCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChartHoverVisible))]
    [NotifyPropertyChangedFor(nameof(ChartHoverSummaryText))]
    private MeasurementSample? _chartHoverSample;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveAndApplyConfigCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAndApplyAndCloseCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreDefaultAddressesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportSettingsProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportSettingsProfileCommand))]
    [NotifyPropertyChangedFor(nameof(SaveAndApplyButtonText))]
    private bool _isSavingSettings;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestSettingsConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestSettingsReadOnceCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestScaleConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreDefaultAddressesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportSettingsProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportSettingsProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestChannelReadCommand))]
    private bool _isRunningSettingsProbe;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestChannelReadCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestSettingsConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestSettingsReadOnceCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAndApplyConfigCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAndApplyAndCloseCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestScaleConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreDefaultAddressesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportSettingsProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportSettingsProfileCommand))]
    private bool _isChannelProbeRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsProbeFailed))]
    private bool _settingsProbeHasResult;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsProbeFailed))]
    private bool _settingsProbeSucceeded;

    [ObservableProperty]
    private string _settingsProbeMessage = "可用此页当前参数进行临时测试；测试不会保存配置，也不会影响主界面的运行连接。";

    [ObservableProperty]
    private string _selectedActivityLogFilter = "全部";

    [ObservableProperty]
    private bool _autoScrollActivityLogs = true;

    [ObservableProperty]
    private bool _settingsSaveSucceeded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HistoryRefreshButtonText))]
    [NotifyCanExecuteChangedFor(nameof(RefreshHistoryCommand))]
    private bool _isRefreshingHistory;

    [ObservableProperty]
    private string _settingsFeedbackMessage = "当前配置有效，与已保存内容一致。";

    [ObservableProperty]
    private string _settingsChangeSummary = string.Empty;

    [ObservableProperty]
    private string _settingsChangeSummaryFull = string.Empty;

    [ObservableProperty]
    private string _dustWeightSourceText = "待录入";

    [ObservableProperty]
    private string _binEmptyWeightSourceText = "待录入";

    [ObservableProperty]
    private string _binAfterWeightSourceText = "待录入";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedHistorySelection))]
    [NotifyCanExecuteChangedFor(nameof(LoadHistorySessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportHistoryExcelCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportHistoryPdfCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteHistorySessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedHistoryTrialCommand))]
    private TestSessionSummary? _selectedHistorySession;

    [ObservableProperty]
    private int? _loadedHistorySessionId;

    /// <summary>采集健康诊断摘要（轮询耗时 p50/p95、迟到、重试/失败、丢轮、尖峰处理），状态栏展示。</summary>
    [ObservableProperty]
    private string _acquisitionDiagnosticsText = "采集诊断: 尚无数据";

    [ObservableProperty]
    private string _historySearchText = string.Empty;

    [ObservableProperty]
    private string _selectedHistoryDateFilter = "全部日期";

    [ObservableProperty]
    private string _selectedHistorySortOrder = "最新优先";

    public MainViewModel(
        DataAcquisitionService acquisitionService,
        ITestDataRepository repository,
        DataExportService exportService,
        IDialogService dialogService,
        IDispatcherService dispatcher,
        IScaleReader? scaleReader = null,
        Func<IScaleReader>? scaleReaderFactory = null)
    {
        _acquisitionService = acquisitionService;
        _repository = repository;
        _exportService = exportService;
        _scaleReader = scaleReader;
        _scaleReaderFactory = scaleReaderFactory ?? (static () => new SerialScaleReader());
        _dialogService = dialogService;
        _dispatcher = dispatcher;

        TriggerChannel = new AddressChannelViewModel(
            "允许采集触发",
            "D3002",
            PlcDataType.Int32,
            requireHoldingRegister: false,
            availableDataTypes: IntegerDataTypes,
            role: "触发开关 · 1 开始 / 0 停止");
        CycleCountChannel = new AddressChannelViewModel(
            "吸灰次数（周期编号）",
            "D3000",
            PlcDataType.UInt32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "次",
            role: "逐次递增 · 归零开启新测试");
        DistanceChannel = new AddressChannelViewModel(
            "吸灰器距离",
            "D3004",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "mm",
            role: "曲线 X 轴");
        PressureChannel = new AddressChannelViewModel(
            "压力", "D3006", PlcDataType.Float32, requireHoldingRegister: true, unit: "N", role: "压力曲线");
        VoltageChannel = new AddressChannelViewModel(
            "电压", "D3008", PlcDataType.Float32, requireHoldingRegister: true, unit: "V", role: "电压采集");
        CurrentChannel = new AddressChannelViewModel(
            "电流", "D3010", PlcDataType.Float32, requireHoldingRegister: true, unit: "A", role: "电流采集");
        PowerChannel = new AddressChannelViewModel(
            "功率", "D3012", PlcDataType.Float32, requireHoldingRegister: true, unit: "W", role: "功率曲线");
        StartPositionChannel = new AddressChannelViewModel(
            "过滤起始位置",
            "D3016",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "mm",
            role: "有效区间下界");
        EndPositionChannel = new AddressChannelViewModel(
            "过滤结束位置",
            "D3018",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "mm",
            role: "有效区间上界");
        ForceDirectionChannel = new AddressChannelViewModel(
            "施力方向",
            "D3034",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            role: "1 推力 / 2 拉力 · 区分曲线",
            probeValueFormatter: readback =>
            {
                var raw = (int)Math.Round(readback.Value);
                return ForceDirectionExtensions.FromPlcValue(readback.Value) switch
                {
                    ForceDirection.Push => $"{raw}（推力）",
                    ForceDirection.Pull => $"{raw}（拉力）",
                    _ => $"{raw}（未知方向，1=推力 / 2=拉力）"
                };
            });
        AshSpreadStartChannel = new AddressChannelViewModel(
            "撒灰起点",
            "D100",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "mm",
            role: "程序信息 · 起点");
        AshSpreadEndChannel = new AddressChannelViewModel(
            "撒灰终点",
            "D200",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "mm",
            role: "程序信息 · 终点");
        AshSpreadCountChannel = new AddressChannelViewModel(
            "撒灰次数",
            "D250",
            PlcDataType.UInt32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "次",
            role: "程序信息 · 独立计数");
        AshPressStartChannel = new AddressChannelViewModel(
            "压灰起点",
            "D400",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "mm",
            role: "程序信息 · 起点");
        AshPressEndChannel = new AddressChannelViewModel(
            "压灰终点",
            "D450",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "mm",
            role: "程序信息 · 终点");
        AshPressCountChannel = new AddressChannelViewModel(
            "压灰次数",
            "D500",
            PlcDataType.UInt32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes,
            unit: "次",
            role: "程序信息 · 独立计数");
        DistanceChannel.SetPositionDecimalPlaces(PositionDecimalPlaces);
        StartPositionChannel.SetPositionDecimalPlaces(PositionDecimalPlaces);
        EndPositionChannel.SetPositionDecimalPlaces(PositionDecimalPlaces);
        AshSpreadStartChannel.SetPositionDecimalPlaces(AshSpreadDecimalPlaces);
        AshSpreadEndChannel.SetPositionDecimalPlaces(AshSpreadDecimalPlaces);
        AshPressStartChannel.SetPositionDecimalPlaces(AshPressDecimalPlaces);
        AshPressEndChannel.SetPositionDecimalPlaces(AshPressDecimalPlaces);
        PressurePlotModel = CreatePlotModel("距离 - 压力曲线", "距离 (mm)", "压力 (N)");
        PowerPlotModel = CreatePlotModel("距离 - 功率曲线", "距离 (mm)", "功率 (W)");
        InitializeSharedPlotInteractions();

        _acquisitionService.StateChanged += OnAcquisitionStateChanged;
        _acquisitionService.TriggerValueUpdated += OnTriggerValueUpdated;
        _acquisitionService.LiveReadingsReceived += OnLiveReadingsReceived;
        _acquisitionService.DisplaySampleReceived += OnDisplaySampleReceived;
        _acquisitionService.SessionStarted += OnSessionStarted;
        _acquisitionService.SessionResumed += OnSessionResumed;
        _acquisitionService.CycleStarted += OnCycleStarted;
        _acquisitionService.CycleCompleted += OnCycleCompleted;
        _acquisitionService.SampleReceived += OnSampleReceived;
        _acquisitionService.SessionCompleted += OnSessionCompleted;
        _acquisitionService.ErrorOccurred += OnErrorOccurred;
        // 秤重随 20 ms 原始样本在其采样时刻取值并随样本携带（避免轮次发布时取到最多晚 1.3 s 的秤值）。
        _acquisitionService.ScaleWeightProvider = () => _scaleReader?.LatestWeight ?? 0f;
        if (_scaleReader is not null)
        {
            _scaleReader.WeightReceived += OnScaleWeightReceived;
            _scaleReader.ErrorOccurred += OnScaleErrorOccurred;
        }
        SubscribeToSettingsEditorChanges();
        RefreshSettingsEditorState();
    }

    partial void OnSelectedPlcSeriesChanged(XinjePlcSeries value)
    {
        foreach (var channel in GetSettingsAddressChannels())
        {
            channel.SetPlcSeries(value);
        }
        RefreshSettingsEditorState();
    }

    partial void OnIpAddressChanged(string value) => RefreshSettingsEditorState();
    partial void OnPortChanged(int value) => RefreshSettingsEditorState();
    partial void OnSlaveIdChanged(byte value) => RefreshSettingsEditorState();
    partial void OnSelectedByteOrderChanged(ByteOrder32 value) => RefreshSettingsEditorState();
    partial void OnTestModeChanged(TestMode value)
    {
        OnPropertyChanged(nameof(IsCarpetMode));
        OnPropertyChanged(nameof(IsHardFloorMode));
        OnPropertyChanged(nameof(IsFloorCreviceMode));
        OnPropertyChanged(nameof(ShowRecommendedDustWeight));
        OnPropertyChanged(nameof(CalculatedDustWeight));
        NotifyWeighingStateChanged();
        OnPropertyChanged(nameof(TestModeDisplayName));
        OnPropertyChanged(nameof(WeighStep1Label));
        OnPropertyChanged(nameof(WeighStep2Label));
        OnPropertyChanged(nameof(WeighStep3Label));
        OnPropertyChanged(nameof(WeighStep1ToolTip));
        OnPropertyChanged(nameof(WeighStep2ToolTip));
        OnPropertyChanged(nameof(WeighStep3ToolTip));
        OnPropertyChanged(nameof(InitialDustLabel));
        if (EvaluationTrials.Any(t => t.Mode != value))
        {
            EvaluationTrials.Clear();
            OnPropertyChanged(nameof(HasEvaluationTrials));
            ClearEvaluationTrialsCommand.NotifyCanExecuteChanged();
        }
        OnPropertyChanged(nameof(MultiTrialEvaluation));
        OnPropertyChanged(nameof(MultiTrialStatusBadge));
        RecalculateUnitEnergyConsumption();
        SyncAcquisitionTestProfile();
        RefreshSettingsEditorState();
    }

    partial void OnBrushWidthMillimetersChanged(float value)
    {
        OnPropertyChanged(nameof(CalculatedDustWeight));
        NotifyWeighingStateChanged();
        SyncAcquisitionTestProfile();
        RecalculateUnitEnergyConsumption();
        RefreshSettingsEditorState();
    }

    partial void OnCreviceLengthMetersChanged(float value)
    {
        OnPropertyChanged(nameof(CalculatedDustWeight));
        NotifyWeighingStateChanged();
        SyncAcquisitionTestProfile();
        RefreshSettingsEditorState();
    }

    partial void OnScalePortNameChanged(string value) => RefreshSettingsEditorState();
    partial void OnScaleBaudRateChanged(int value)
    {
        EnsureScaleBaudRateOption(value);
        RefreshSettingsEditorState();
    }

    private void EnsureScaleBaudRateOption(int baudRate)
    {
        if (baudRate >= AcquisitionLimits.ScaleBaudRateMin &&
            baudRate <= AcquisitionLimits.ScaleBaudRateMax &&
            !ScaleBaudRateOptions.Contains(baudRate))
        {
            // 导入或旧配置可能包含范围内但非标准档位的波特率，保留它作为可选项，避免下拉清空当前值。
            ScaleBaudRateOptions.Add(baudRate);
        }
    }
    partial void OnScaleCaptureMillisecondsChanged(int value) => RefreshSettingsEditorState();
    partial void OnReportOutputDirectoryChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportTemplateFileNameChanged(string value) => RefreshSettingsEditorState();
    partial void OnOpenReportAfterExportChanged(bool value) => RefreshSettingsEditorState();
    partial void OnReportCompanyNameChineseChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportCompanyNameEnglishChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportProductNumberChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportProductNameChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportOperatorChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportTestNumberChineseChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportTestNumberEnglishChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportDepartmentChineseChanged(string value) => RefreshSettingsEditorState();
    partial void OnReportDepartmentEnglishChanged(string value) => RefreshSettingsEditorState();

    partial void OnDustWeightChanged(float value)
    {
        if (!_suppressWeightSourceUpdate)
        {
            DustWeightSourceText = value > 0f ? "手工输入" : "待录入";
        }

        NotifyWeighingStateChanged();
        SyncSessionWeights();
    }

    partial void OnBinEmptyWeightChanged(float value)
    {
        if (!_suppressWeightSourceUpdate)
        {
            BinEmptyWeightSourceText = value > 0f ? "手工输入" : "待录入";
        }

        NotifyWeighingStateChanged();
        SyncSessionWeights();
    }

    partial void OnBinAfterWeightChanged(float value)
    {
        if (!_suppressWeightSourceUpdate)
        {
            BinAfterWeightSourceText = value > 0f ? "手工输入" : "待录入";
        }

        NotifyWeighingStateChanged();
        SyncSessionWeights();
    }

    partial void OnHistorySearchTextChanged(string value) => RebuildVisibleHistorySessions();
    partial void OnSelectedHistoryDateFilterChanged(string value) => RebuildVisibleHistorySessions();
    partial void OnSelectedHistorySortOrderChanged(string value) => RebuildVisibleHistorySessions();
    partial void OnSelectedActivityLogFilterChanged(string value) => RebuildVisibleActivityLogs();

    partial void OnStatusMessageChanged(string value)
    {
        StatusMessageTimestamp = DateTime.Now;
    }

    private void SyncSessionWeights()
    {
        if (_suppressWeightPersistence)
        {
            return;
        }

        if (_activeSessionSummary is not null)
        {
            _activeSessionSummary = _activeSessionSummary with
            {
                DustWeight = DustWeight,
                BinEmptyWeight = BinEmptyWeight,
                BinAfterWeight = BinAfterWeight,
                TestMode = TestMode,
                BrushWidthMillimeters = BrushWidthMillimeters,
                CreviceLengthMeters = CreviceLengthMeters
            };
        }

        if (_lastCompletedSessionSummary is not null)
        {
            _lastCompletedSessionSummary = _lastCompletedSessionSummary with
            {
                DustWeight = DustWeight,
                BinEmptyWeight = BinEmptyWeight,
                BinAfterWeight = BinAfterWeight,
                TestMode = TestMode,
                BrushWidthMillimeters = BrushWidthMillimeters,
                CreviceLengthMeters = CreviceLengthMeters
            };
        }

        var dust = DustWeight;
        var empty = BinEmptyWeight;
        var after = BinAfterWeight;
        QueuePersistence(async () =>
        {
            var targetId = _activeDbSessionId ?? _lastCompletedDbSessionId;
            if (targetId is int sessionId)
            {
                await _repository.UpdateSessionWeightsAsync(sessionId, dust, empty, after).ConfigureAwait(false);
                await RefreshHistoryCoreAsync().ConfigureAwait(false);
            }
        });
    }

    partial void OnUseSimulatorChanged(bool value)
    {
        if (value && !_isSettingsDialogOpen)
        {
            IsSimulationToolsOpen = true;
        }

        RefreshSettingsEditorState();
        if (_isSettingsDialogOpen || _suppressSimulatorAutoSwitch || !_isInitialized || _isDisposed)
        {
            return;
        }

        _ = SwitchModeAndReconnectAsync(persistUseSimulator: true);
    }

    public async Task InitializeAsync()
    {
        if (_isInitialized)
        {
            return;
        }

        await _repository.EnsureInitializedAsync();
        var settings = await _repository.GetOrCreateSettingsAsync();
        _savedSettings = settings.Clone();
        ApplySettingsToViewModel(settings);
        _acquisitionService.UpdateSettings(settings);
        UpdatePlotAxisTitles(settings);
        await RefreshHistoryCoreAsync();
        _isInitialized = true;
        await ReconnectScaleReaderAsync(settings, logFailure: true);
        AppendLog($"系统已初始化，目标PLC {settings.IpAddress}:{settings.Port}，采集间隔 {DataAcquisitionService.FixedSampleIntervalMs}ms，开始自动连接并监听。");
        StartAutoConnectionSupervisor();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (!_dialogService.PromptPassword("系统设置验证", "请输入密码以打开系统设置。", SettingsAccessPassword))
        {
            return;
        }

        _isSettingsDialogOpen = true;
        SettingsSaveSucceeded = false;
        SettingsProbeHasResult = false;
        SettingsProbeSucceeded = false;
        SettingsProbeMessage = "准备测试：将使用此页当前参数建立临时连接，不会保存配置或影响主界面的运行连接。";
        ScaleProbeHasResult = false;
        ScaleProbeSucceeded = false;
        ScaleProbeMessage = "可用此页当前串口参数测试电子秤连接并读取一次重量；不会保存配置，也不会断开主界面的电子秤连接。";
        RefreshAvailableScalePorts();
        RefreshSettingsEditorState();
        try
        {
            _dialogService.ShowSettings(this);
        }
        finally
        {
            _isSettingsDialogOpen = false;
            RefreshSettingsEditorState();
        }
    }

    [RelayCommand]
    private void RefreshAvailableScalePorts()
    {
        var availablePorts = SerialScaleReader.GetAvailablePortNames();
        AvailableScalePorts.Clear();
        foreach (var portName in availablePorts)
        {
            AvailableScalePorts.Add(portName);
        }

        AvailableScalePortsSummary = availablePorts.Length == 0
            ? "未检测到可用串口；请连接电子秤后点击“刷新”。"
            : $"检测到 {availablePorts.Length} 个可用串口：{string.Join("、", availablePorts)}；留空时自动选择第一个。";
    }

    [RelayCommand(CanExecute = nameof(CanTestScaleConnection))]
    private async Task TestScaleConnectionAsync()
    {
        var settings = BuildSettingsSnapshot();
        if (ScaleBaudRateValidationMessage.Length > 0 || ScaleCaptureValidationMessage.Length > 0)
        {
            ScaleProbeSucceeded = false;
            ScaleProbeHasResult = true;
            ScaleProbeMessage = ScaleBaudRateValidationMessage.Length > 0
                ? ScaleBaudRateValidationMessage
                : ScaleCaptureValidationMessage;
            return;
        }

        IsRunningScaleProbe = true;
        ScaleProbeHasResult = false;
        ScaleProbeSucceeded = false;
        var targetPortText = string.IsNullOrWhiteSpace(settings.ScalePortName)
            ? "自动选择可用串口"
            : settings.ScalePortName;
        ScaleProbeMessage = $"正在使用 {targetPortText} @ {settings.ScaleBaudRate} bps 读取一次电子秤重量...";

        IScaleReader? probeReader = null;
        var reuseMainReader = false;
        try
        {
            // 当前参数与主界面已连接的电子秤参数一致时，直接复用主连接，避免重复打开同一串口失败。
            if (_scaleReader is { IsConnected: true } &&
                _savedSettings is not null &&
                string.Equals(
                    _savedSettings.ScalePortName.Trim(),
                    settings.ScalePortName,
                    StringComparison.OrdinalIgnoreCase) &&
                _savedSettings.ScaleBaudRate == settings.ScaleBaudRate)
            {
                probeReader = _scaleReader;
                reuseMainReader = true;
            }
            else
            {
                probeReader = _scaleReaderFactory();
                await probeReader.ConnectAsync(settings.ScalePortName, settings.ScaleBaudRate)
                    .ConfigureAwait(false);
            }

            var weight = await probeReader.ReadWeightAsync(settings.ScaleCaptureMilliseconds)
                .ConfigureAwait(false);
            var activePortName = probeReader.ActivePortName ?? settings.ScalePortName;
            var sourceNote = reuseMainReader ? "（复用主界面当前连接）" : "（临时连接，已释放）";
            _dispatcher.Invoke(() =>
            {
                ScaleProbeSucceeded = true;
                ScaleProbeHasResult = true;
                ScaleProbeMessage =
                    $"电子秤读取成功：{activePortName} · 波特率 {settings.ScaleBaudRate} · 重量 {weight:F2}{sourceNote}";
            });
        }
        catch (UnauthorizedAccessException)
        {
            _dispatcher.Invoke(() =>
            {
                ScaleProbeSucceeded = false;
                ScaleProbeHasResult = true;
                ScaleProbeMessage = string.IsNullOrWhiteSpace(settings.ScalePortName)
                    ? "电子秤测试失败：自动选中的串口正被其他程序占用，请关闭占用程序或在设置中指定串口后重试。"
                    : $"电子秤测试失败：串口 {settings.ScalePortName} 正被其他程序或主界面连接占用；如刚修改了串口参数，请保存并应用后重连，或先在主界面断开占用。";
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                ScaleProbeSucceeded = false;
                ScaleProbeHasResult = true;
                ScaleProbeMessage = $"电子秤测试失败：{ex.Message}";
            });
        }
        finally
        {
            if (probeReader is not null && !reuseMainReader)
            {
                try
                {
                    await probeReader.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 临时测试连接释放失败不影响测试结果展示。
                }
            }

            _dispatcher.Invoke(() => IsRunningScaleProbe = false);
        }
    }

    private bool CanTestScaleConnection() =>
        !IsRunningScaleProbe &&
        !IsSavingSettings &&
        !IsRunningSettingsProbe &&
        !IsChannelProbeRunning &&
        ScaleBaudRateValidationMessage.Length == 0 &&
        ScaleCaptureValidationMessage.Length == 0;

    [RelayCommand]
    private void OpenSimulationTools()
    {
        IsSimulationToolsOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanSaveAndApplyConfig))]
    private async Task SaveAndApplyConfigAsync()
    {
        RefreshSettingsEditorState();
        if (!TryBuildSettings(out var settings, out var error))
        {
            SettingsFeedbackMessage = $"无法保存：{error}";
            _dialogService.ShowError("设置尚未完善", error!);
            return;
        }

        if (AcquisitionState == AcquisitionState.Acquiring &&
            !_dialogService.Confirm(
                "中断当前采集",
                "当前正在采集数据。保存并应用后系统将按新参数重新连接 PLC，当前采集会被中断。\n\n是否继续保存并应用？"))
        {
            SettingsFeedbackMessage = "已取消保存；当前采集继续进行，未做任何更改。";
            return;
        }

        IsSavingSettings = true;
        SettingsSaveSucceeded = false;
        SettingsFeedbackMessage = "正在保存设置，并重新连接 PLC 与电子秤...";
        try
        {
            await _repository.SaveSettingsAsync(settings);
            _savedSettings = settings.Clone();
            ApplySettingsToViewModel(settings);
            _acquisitionService.UpdateSettings(settings);
            UpdatePlotAxisTitles(settings);
            AppendLog($"已保存配置：PLC={settings.IpAddress}:{settings.Port}, 间隔={DataAcquisitionService.FixedSampleIntervalMs}ms, 串口电子秤={settings.ScalePortName} @{settings.ScaleBaudRate}, 次数={settings.CycleCountAddress}, 触发={settings.TriggerAddress}, 起始位置={settings.StartPositionAddress}, 结束位置={settings.EndPositionAddress}。");
            await ReconnectScaleReaderAsync(settings, logFailure: true);
            await SwitchModeAndReconnectAsync(persistUseSimulator: false);

            ScaleProbeHasResult = false;
            ScaleProbeSucceeded = false;
            ScaleProbeMessage = "设置已保存并应用，电子秤已按新参数重新连接；可再次测试确认读数。";
            SettingsSaveSucceeded = true;
            SettingsFeedbackMessage = "设置已保存并应用，系统正在使用新参数重新连接。";
            SetStatusMessage("设置已保存并应用，正在使用新参数重新连接...", UiMessageSeverity.Info);
        }
        catch (Exception ex)
        {
            SettingsSaveSucceeded = false;
            SettingsFeedbackMessage = $"设置未能保存或应用：{ex.Message}";
            _dialogService.ShowError("保存失败", ex.Message);
        }
        finally
        {
            IsSavingSettings = false;
            RefreshSettingsEditorState(preserveFeedback: true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveAndApplyConfig))]
    private async Task SaveAndApplyAndCloseAsync()
    {
        await SaveAndApplyConfigAsync();
        if (SettingsSaveSucceeded)
        {
            SettingsSavedAndCloseRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool CanSaveAndApplyConfig() =>
        !IsSavingSettings && !IsChannelProbeRunning && !IsRunningScaleProbe && IsSettingsConfigurationValid;

    [RelayCommand(CanExecute = nameof(CanRunSettingsProbe))]
    private Task TestSettingsConnectionAsync() => RunSettingsProbeAsync(readOnce: false);

    [RelayCommand(CanExecute = nameof(CanRunSettingsProbe))]
    private Task TestSettingsReadOnceAsync() => RunSettingsProbeAsync(readOnce: true);

    [RelayCommand(CanExecute = nameof(CanTestChannelRead))]
    private async Task TestChannelReadAsync(AddressChannelViewModel? channel)
    {
        if (channel is null || !channel.IsValid)
        {
            return;
        }

        var channelKey = ResolveChannelKey(channel);
        if (channelKey is null)
        {
            return;
        }

        if (!TryBuildSettings(out var settings, out var error))
        {
            channel.SetProbeError(error ?? "当前设置无效");
            return;
        }

        IsChannelProbeRunning = true;
        channel.IsProbing = true;
        try
        {
            var readback = await _acquisitionService
                .TestReadChannelAsync(settings, channelKey)
                .ConfigureAwait(false);
            _dispatcher.Invoke(() => channel.SetProbeResult(readback));
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => channel.SetProbeError(ex.Message));
        }
        finally
        {
            _dispatcher.Invoke(() =>
            {
                channel.IsProbing = false;
                IsChannelProbeRunning = false;
            });
        }
    }

    private bool CanTestChannelRead(AddressChannelViewModel? channel) =>
        !IsRunningSettingsProbe &&
        !IsChannelProbeRunning &&
        !IsRunningScaleProbe &&
        !IsSavingSettings &&
        IsSettingsConfigurationValid &&
        channel is { IsValid: true };

    private string? ResolveChannelKey(AddressChannelViewModel channel)
    {
        if (ReferenceEquals(channel, TriggerChannel)) return PlcReadbackChannelKeys.Trigger;
        if (ReferenceEquals(channel, CycleCountChannel)) return PlcReadbackChannelKeys.CycleCount;
        if (ReferenceEquals(channel, DistanceChannel)) return PlcReadbackChannelKeys.Distance;
        if (ReferenceEquals(channel, PressureChannel)) return PlcReadbackChannelKeys.Pressure;
        if (ReferenceEquals(channel, VoltageChannel)) return PlcReadbackChannelKeys.Voltage;
        if (ReferenceEquals(channel, CurrentChannel)) return PlcReadbackChannelKeys.Current;
        if (ReferenceEquals(channel, PowerChannel)) return PlcReadbackChannelKeys.Power;
        if (ReferenceEquals(channel, StartPositionChannel)) return PlcReadbackChannelKeys.StartPosition;
        if (ReferenceEquals(channel, EndPositionChannel)) return PlcReadbackChannelKeys.EndPosition;
        if (ReferenceEquals(channel, ForceDirectionChannel)) return PlcReadbackChannelKeys.ForceDirection;
        if (ReferenceEquals(channel, AshSpreadStartChannel)) return PlcReadbackChannelKeys.AshSpreadStart;
        if (ReferenceEquals(channel, AshSpreadEndChannel)) return PlcReadbackChannelKeys.AshSpreadEnd;
        if (ReferenceEquals(channel, AshPressStartChannel)) return PlcReadbackChannelKeys.AshPressStart;
        if (ReferenceEquals(channel, AshPressEndChannel)) return PlcReadbackChannelKeys.AshPressEnd;
        if (ReferenceEquals(channel, AshSpreadCountChannel)) return PlcReadbackChannelKeys.AshSpreadCount;
        if (ReferenceEquals(channel, AshPressCountChannel)) return PlcReadbackChannelKeys.AshPressCount;
        return null;
    }

    private async Task RunSettingsProbeAsync(bool readOnce)
    {
        RefreshSettingsEditorState();
        ClearAllChannelProbeResults();
        if (!TryBuildSettings(out var settings, out var error))
        {
            SettingsProbeHasResult = true;
            SettingsProbeSucceeded = false;
            SettingsProbeMessage = $"当前设置无法测试：{error} 请先修正后重试。";
            return;
        }

        IsRunningSettingsProbe = true;
        SettingsProbeHasResult = false;
        SettingsProbeSucceeded = false;
        SettingsProbeMessage = readOnce
            ? "正在使用当前参数连接 PLC，并读取一次数据..."
            : "正在使用当前参数测试 PLC 连接...";
        try
        {
            if (readOnce)
            {
                var result = await _acquisitionService.TestReadOnceAsync(settings).ConfigureAwait(false);
                _dispatcher.Invoke(() =>
                {
                    SettingsProbeSucceeded = true;
                    SettingsProbeHasResult = true;
                    SettingsProbeMessage =
                        $"读取成功：允许采集={result.TriggerValue}，吸灰次数={result.CycleCount}，施力方向={result.ForceDirection.ToDisplayText()}，" +
                        $"距离={PositionValueFormat.Format(result.Distance, PositionDecimalPlaces)} mm，" +
                        $"压力={result.Pressure:F2} N，电压={result.Voltage:F2} V，电流={result.Current:F2} A，" +
                        $"功率={result.Power:F2} W。此次仅测试 PLC 数据，不读取电子秤。";
                    ApplyProbeReadbacks(result);
                });
            }
            else
            {
                await _acquisitionService.TestConnectionAsync(settings).ConfigureAwait(false);
                _dispatcher.Invoke(() =>
                {
                    SettingsProbeSucceeded = true;
                    SettingsProbeHasResult = true;
                    SettingsProbeMessage = settings.UseSimulator
                        ? "模拟 PLC 连接测试成功；当前主连接未改变。"
                        : $"连接测试成功：{settings.IpAddress}:{settings.Port}；当前主连接未改变。";
                });
            }
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                SettingsProbeSucceeded = false;
                SettingsProbeHasResult = true;
                SettingsProbeMessage = $"测试失败：{ex.Message} 请核对连接参数和设备状态后重试。";
            });
        }
        finally
        {
            _dispatcher.Invoke(() => IsRunningSettingsProbe = false);
        }
    }

    private bool CanRunSettingsProbe() =>
        !IsRunningSettingsProbe && !IsChannelProbeRunning && !IsRunningScaleProbe && IsSettingsConfigurationValid;

    private void ClearAllChannelProbeResults()
    {
        foreach (var channel in GetSettingsAddressChannels())
        {
            channel.ClearProbeResult();
        }
    }

    private void ApplyProbeReadbacks(PlcReadbackResult result)
    {
        Apply(TriggerChannel, PlcReadbackChannelKeys.Trigger);
        Apply(CycleCountChannel, PlcReadbackChannelKeys.CycleCount);
        Apply(DistanceChannel, PlcReadbackChannelKeys.Distance);
        Apply(PressureChannel, PlcReadbackChannelKeys.Pressure);
        Apply(VoltageChannel, PlcReadbackChannelKeys.Voltage);
        Apply(CurrentChannel, PlcReadbackChannelKeys.Current);
        Apply(PowerChannel, PlcReadbackChannelKeys.Power);
        Apply(StartPositionChannel, PlcReadbackChannelKeys.StartPosition);
        Apply(EndPositionChannel, PlcReadbackChannelKeys.EndPosition);
        Apply(ForceDirectionChannel, PlcReadbackChannelKeys.ForceDirection);
        Apply(AshSpreadStartChannel, PlcReadbackChannelKeys.AshSpreadStart);
        Apply(AshSpreadEndChannel, PlcReadbackChannelKeys.AshSpreadEnd);
        Apply(AshPressStartChannel, PlcReadbackChannelKeys.AshPressStart);
        Apply(AshPressEndChannel, PlcReadbackChannelKeys.AshPressEnd);
        Apply(AshSpreadCountChannel, PlcReadbackChannelKeys.AshSpreadCount);
        Apply(AshPressCountChannel, PlcReadbackChannelKeys.AshPressCount);

        void Apply(AddressChannelViewModel channel, string key)
        {
            if (result.ChannelReadbacks.TryGetValue(key, out var readback))
            {
                channel.SetProbeResult(readback);
            }
            else
            {
                channel.ClearProbeResult();
            }
        }
    }

    [RelayCommand]
    private void ToggleChannelDetails(AddressChannelViewModel? channel)
    {
        if (channel is null)
        {
            return;
        }

        var shouldExpand = !channel.IsDetailExpanded;
        foreach (var candidate in GetSettingsAddressChannels())
        {
            candidate.IsDetailExpanded = false;
        }

        channel.IsDetailExpanded = shouldExpand;
    }

    private bool CanEditAddressProfile() =>
        !IsSavingSettings && !IsRunningSettingsProbe && !IsChannelProbeRunning && !IsRunningScaleProbe;

    private bool CanExportSettingsProfile() =>
        CanEditAddressProfile() && IsSettingsConfigurationValid;

    [RelayCommand(CanExecute = nameof(CanEditAddressProfile))]
    private void RestoreDefaultAddresses()
    {
        if (!_dialogService.Confirm(
                "恢复默认地址",
                $"将把全部 {GetSettingsAddressChannels().Length} 个通道的 PLC 地址与数据类型恢复为默认值，并覆盖当前尚未保存的地址修改。\n\n是否继续？"))
        {
            return;
        }

        var defaults = new AcquisitionSettings { PlcSeries = SelectedPlcSeries };
        ApplyAddressChannelsToViewModel(defaults);
        ClearAllChannelProbeResults();
        SettingsProbeHasResult = false;
        SettingsProbeSucceeded = false;
        SettingsProbeMessage = "PLC 地址已恢复默认值；请测试后再保存并应用。";
        RefreshSettingsEditorState(preserveFeedback: true);
        SettingsFeedbackMessage = IsSettingsDirty
            ? "已恢复默认 PLC 地址与数据类型（尚未保存），请检查并点击“保存并应用”。"
            : "PLC 地址与数据类型已与默认配置一致。";
    }

    private LocalDataLayout ResolveDataLayout() =>
        _repository is IDataDirectoryProvider provider
            ? provider.DataLayout
            : AppStoragePaths.Default;

    [RelayCommand(CanExecute = nameof(CanExportSettingsProfile))]
    private void ExportSettingsProfile()
    {
        var defaultPath = Path.Combine(
            ResolveDataLayout().ConfigDirectory,
            "DustEfficiencyTest_settings.json");
        var filePath = _dialogService.ShowSaveFileDialog(
            "导出设置配置",
            "JSON 配置文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            defaultPath);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var layout = ResolveDataLayout();
            SettingsProfileService.BackupBeforeOverwrite(filePath, layout);
            var settings = BuildSettingsSnapshot();
            var json = SettingsProfileService.Serialize(settings);
            LocalDataBackupManager.WriteJsonAtomically(filePath, json);
            SettingsFeedbackMessage = $"配置已导出：{filePath}";
        }
        catch (Exception ex)
        {
            SettingsFeedbackMessage = $"导出配置失败：{ex.Message}";
            _dialogService.ShowError("导出配置失败", ex.Message);
        }
    }

    [RelayCommand]
    private void OpenBackupFolder()
    {
        try
        {
            var backupDirectory = ResolveDataLayout().BackupsDirectory;
            Directory.CreateDirectory(backupDirectory);
            _dialogService.OpenFile(backupDirectory);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("打开备份目录失败", ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditAddressProfile))]
    private void ImportSettingsProfile()
    {
        var filePath = _dialogService.ShowOpenFileDialog(
            "导入设置配置",
            "JSON 配置文件 (*.json)|*.json|所有文件 (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(filePath);
            var imported = SettingsProfileService.Deserialize(json);
            if (imported.ProfileVersion > AcquisitionLimits.CurrentProfileVersion)
            {
                throw new InvalidDataException(
                    $"配置文件版本（{imported.ProfileVersion}）高于当前程序支持的版本（{AcquisitionLimits.CurrentProfileVersion}），请升级程序后再导入。");
            }

            imported.ProfileVersion = AcquisitionLimits.CurrentProfileVersion;
            DataAcquisitionService.ValidateSettings(imported);
            if (!_dialogService.Confirm(
                    "导入设置配置",
                    $"将用配置文件“{Path.GetFileName(filePath)}”覆盖设置页中的所有内容（包括尚未保存的修改）。\n导入后在点击“保存并应用”前，不会影响当前运行连接。\n\n是否继续导入？"))
            {
                SettingsFeedbackMessage = "已取消导入配置，当前设置内容保持不变。";
                return;
            }

            ApplySettingsToViewModel(imported);
            ClearAllChannelProbeResults();
            SettingsProbeHasResult = false;
            SettingsProbeSucceeded = false;
            SettingsProbeMessage = "已导入配置；请使用当前参数测试后再保存并应用。";
            ScaleProbeHasResult = false;
            ScaleProbeSucceeded = false;
            ScaleProbeMessage = "已导入配置；可使用导入后的串口参数测试电子秤读取，保存并应用前不影响主界面连接。";
            SettingsFeedbackMessage = IsSettingsDirty
                ? $"已从 {Path.GetFileName(filePath)} 导入配置（尚未保存），请检查并测试后保存。"
                : $"已从 {Path.GetFileName(filePath)} 导入配置，内容与已保存配置一致。";
        }
        catch (Exception ex)
        {
            SettingsFeedbackMessage = $"导入配置失败：{ex.Message}";
            _dialogService.ShowError("导入配置失败", ex.Message);
        }
    }

    [RelayCommand]
    private void BrowseReportOutputDirectory()
    {
        var initialDirectory = ResolveReportOutputDirectory();
        var selectedDirectory = _dialogService.ShowFolderBrowserDialog("选择报表输出目录", initialDirectory);
        if (!string.IsNullOrWhiteSpace(selectedDirectory))
        {
            ReportOutputDirectory = selectedDirectory;
        }
    }

    [RelayCommand]
    private void BrowseReportTemplateFile()
    {
        var selectedFile = _dialogService.ShowOpenFileDialog(
            "选择 Excel 报表模板",
            "Excel 模板 (*.xlsx)|*.xlsx|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(selectedFile))
        {
            ReportTemplateFileName = selectedFile;
        }
    }

    [RelayCommand]
    private void OpenReportOutputDirectory()
    {
        try
        {
            var directory = ResolveReportOutputDirectory();
            Directory.CreateDirectory(directory);
            _dialogService.OpenFile(directory);
            SettingsFeedbackMessage = $"已打开报表输出目录：{directory}";
        }
        catch (Exception ex)
        {
            SettingsFeedbackMessage = $"无法打开报表输出目录：{ex.Message}";
        }
    }

    private async Task ReconnectScaleReaderAsync(
        AcquisitionSettings settings,
        bool logFailure)
    {
        if (_scaleReader is null)
        {
            ScaleConnectionStatusText = "电子秤读取服务未启用";
            return;
        }

        try
        {
            await _scaleReader.DisconnectAsync().ConfigureAwait(false);
            await _scaleReader.ConnectAsync(
                settings.ScalePortName,
                settings.ScaleBaudRate).ConfigureAwait(false);
            _dispatcher.Invoke(() =>
            {
                ScaleConnectionStatusText =
                    $"已连接 {_scaleReader.ActivePortName ?? settings.ScalePortName} · 波特率 {settings.ScaleBaudRate}";
                AppendLog($"串口电子秤已连接: {ScaleConnectionStatusText}。");
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                ScaleConnectionStatusText = $"电子秤未连接 · {ex.Message}";
                if (logFailure)
                {
                    AppendLog(
                        $"电子秤串口连接失败: {ex.Message}。请检查设置，必要时可在主界面手工录入重量。",
                        UiMessageSeverity.Warning);
                }
            });
        }
    }

    private void OnScaleWeightReceived(object? sender, ScaleWeightReceivedEventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            LatestScaleWeight = e.Weight;
            LastScaleDataReceivedAt = e.ReceivedAt;
            ScaleConnectionStatusText =
                $"{e.PortName} · 波特率 {ScaleBaudRate} · 最近收到 {e.ReceivedAt:HH:mm:ss}";
        });
    }

    private void OnScaleErrorOccurred(object? sender, string message)
    {
        _dispatcher.Invoke(() =>
        {
            ScaleConnectionStatusText = $"串口异常 · {message}";
            AppendLog(message, UiMessageSeverity.Warning);
        });
    }

    private void SyncAcquisitionTestProfile()
    {
        if (BrushWidthMillimeters <= 20f || CreviceLengthMeters <= 0f)
        {
            return;
        }

        var settings = _acquisitionService.CurrentSettings;
        settings.TestMode = TestMode;
        settings.BrushWidthMillimeters = BrushWidthMillimeters;
        settings.CreviceLengthMeters = CreviceLengthMeters;
        _acquisitionService.UpdateSettings(settings);

        if (_activeSessionSummary is not null)
        {
            _activeSessionSummary = _activeSessionSummary with
            {
                TestMode = TestMode,
                BrushWidthMillimeters = BrushWidthMillimeters,
                CreviceLengthMeters = CreviceLengthMeters
            };
        }
    }

    private sealed class CycleEnergyCacheEntry
    {
        public List<MeasurementSample> InRangeSamples { get; } = new();
        public double TimeWeightedPower { get; set; }
        public double? MeasuredSpeed { get; set; }
        public bool Dirty { get; set; }
    }

    private void ResetEnergyCalculationCache()
    {
        _energyCycleCache.Clear();
        _energyCycleOrder.Clear();
    }

    private void RebuildEnergyCalculationCache(IReadOnlyList<MeasurementSample> samples)
    {
        ResetEnergyCalculationCache();
        for (var i = 0; i < samples.Count; i++)
        {
            RegisterSampleForEnergyCalculation(samples[i]);
        }
    }

    /// <summary>
    /// 把样本登记到所属采集次数的缓存中（仅有效区间内样本参与功率/速度计算）。
    /// 采集次数按首次出现顺序记录，与原先 GroupBy 的分组顺序保持一致。
    /// </summary>
    private void RegisterSampleForEnergyCalculation(MeasurementSample sample)
    {
        var cycle = Math.Max(1, sample.CycleNumber);
        if (!_energyCycleCache.TryGetValue(cycle, out var entry))
        {
            entry = new CycleEnergyCacheEntry();
            _energyCycleCache.Add(cycle, entry);
            _energyCycleOrder.Add(cycle);
        }

        if (sample.IsInPositionRange)
        {
            entry.InRangeSamples.Add(sample);
            entry.Dirty = true;
        }
    }

    private void RecalculateUnitEnergyConsumption()
    {
        // 仅重算有新样本的采集次数，避免每次采样都全量分组排序所有历史样本。
        for (var i = 0; i < _energyCycleOrder.Count; i++)
        {
            var entry = _energyCycleCache[_energyCycleOrder[i]];
            if (!entry.Dirty)
            {
                continue;
            }

            entry.TimeWeightedPower = CarpetCleaningEnergyCalculator.CalculateTimeWeightedAveragePower(entry.InRangeSamples);
            entry.MeasuredSpeed = CarpetCleaningEnergyCalculator.CalculateMeasuredSpeedMetersPerSecond(entry.InRangeSamples);
            entry.Dirty = false;
        }

        UnitEnergyConsumption = CalculateUnitEnergyConsumptionFromCache();
        MeasuredSpeedMetersPerSecond = CalculateMeasuredSpeedFromCache();
    }

    private float CalculateUnitEnergyConsumptionFromCache()
    {
        if (BrushWidthMillimeters <= 0f || _activeSamples.Count == 0)
        {
            return 0f;
        }

        List<double>? powers = null;
        for (var i = 0; i < _energyCycleOrder.Count; i++)
        {
            var power = _energyCycleCache[_energyCycleOrder[i]].TimeWeightedPower;
            if (power > 0d)
            {
                (powers ??= new List<double>(_energyCycleOrder.Count)).Add(power);
            }
        }

        if (powers is null || powers.Count == 0)
        {
            return 0f;
        }

        var result = new CarpetCleaningEnergyCalculator().Calculate(
            BrushWidthMillimeters / 1000d,
            powers,
            TestMode);
        return (float)result.EnergyConsumptionFor1SquareMeter;
    }

    private double? CalculateMeasuredSpeedFromCache()
    {
        if (_activeSamples.Count < 2)
        {
            return null;
        }

        var count = 0;
        var sum = 0d;
        for (var i = 0; i < _energyCycleOrder.Count; i++)
        {
            var speed = _energyCycleCache[_energyCycleOrder[i]].MeasuredSpeed;
            if (speed.HasValue)
            {
                sum += speed.Value;
                count++;
            }
        }

        return count > 0
            ? Math.Round(sum / count, 3)
            : null;
    }

    [RelayCommand(CanExecute = nameof(CanDiscardSettingsChanges))]
    private void DiscardSettingsChanges()
    {
        if (!_dialogService.Confirm(
                "放弃未保存的修改",
                "将把全部设置还原为上次保存并应用的值，当前未保存的修改会被丢弃。\n\n是否继续？"))
        {
            return;
        }

        RestoreSavedSettings();
        SettingsFeedbackMessage = "已放弃未保存的修改，全部设置已还原为上次保存的配置。";
    }

    private bool CanDiscardSettingsChanges() => IsSettingsDirty && !IsSavingSettings;

    public void RestoreSavedSettings()
    {
        if (_savedSettings is not null)
        {
            var simulatorChanged = UseSimulator != _savedSettings.UseSimulator;
            ApplySettingsToViewModel(_savedSettings);
            if (simulatorChanged && !_isSettingsDialogOpen && _isInitialized && !_isDisposed)
            {
                _ = SwitchModeAndReconnectAsync(persistUseSimulator: false);
            }

            SettingsSaveSucceeded = false;
            RefreshSettingsEditorState();
            ClearAllChannelProbeResults();
            SettingsProbeHasResult = false;
            SettingsProbeSucceeded = false;
            SettingsProbeMessage = "将使用已保存参数进行临时连接测试，不会保存新设置或影响当前通讯。";
            ScaleProbeHasResult = false;
            ScaleProbeSucceeded = false;
            ScaleProbeMessage = "已放弃未保存的修改；可测试已保存的电子秤串口参数，不会影响主界面当前连接。";
        }
    }

    private void StartAutoConnectionSupervisor()
    {
        if (_isDisposed)
        {
            return;
        }

        _autoConnectionCts?.Cancel();
        _autoConnectionCts?.Dispose();
        _autoConnectionCts = new CancellationTokenSource();
        var token = _autoConnectionCts.Token;
        _autoConnectionTask = Task.Run(() => RunAutoConnectionSupervisorAsync(token));
    }

    private async Task StopAutoConnectionSupervisorAsync()
    {
        if (_autoConnectionCts is not null)
        {
            await _autoConnectionCts.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await _autoConnectionTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _dispatcher.Invoke(() => ReconnectCountdownSeconds = 0);
    }

    private async Task SwitchModeAndReconnectAsync(bool persistUseSimulator)
    {
        if (_isDisposed)
        {
            return;
        }

        await StopAutoConnectionSupervisorAsync().ConfigureAwait(false);
        await _connectionLifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _acquisitionService.DisconnectAsync().ConfigureAwait(false);
            if (persistUseSimulator && TryBuildSettings(out var updated, out _))
            {
                await _repository.SaveSettingsAsync(updated).ConfigureAwait(false);
                _savedSettings = updated.Clone();
            }
        }
        finally
        {
            _connectionLifecycleLock.Release();
        }

        StartAutoConnectionSupervisor();
    }

    private async Task RunAutoConnectionSupervisorAsync(CancellationToken ct)
    {
        string? lastLoggedError = null;

        while (!ct.IsCancellationRequested && !_isDisposed)
        {
            var reconnectPending = false;
            var needsConnect = !_acquisitionService.IsConnected ||
                               _acquisitionService.State is AcquisitionState.Disconnected or AcquisitionState.Error;

            if (needsConnect)
            {
                if (!TryBuildConnectionSettings(out var settings, out var validationError))
                {
                    _dispatcher.Invoke(() =>
                    {
                        ReconnectCountdownSeconds = 0;
                        SetStatusMessage($"配置无效，暂停自动连接: {validationError}", UiMessageSeverity.Warning);
                    });
                }
                else
                {
                    await _connectionLifecycleLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (ct.IsCancellationRequested || _isDisposed)
                        {
                            break;
                        }

                        _dispatcher.Invoke(() =>
                        {
                            AcquisitionState = AcquisitionState.Connecting;
                            ReconnectCountdownSeconds = 0;
                            SetStatusMessage(
                                settings.UseSimulator
                                    ? "正在自动启动模拟PLC..."
                                    : $"正在自动连接 PLC {settings.IpAddress}:{settings.Port} ...",
                                UiMessageSeverity.Info);
                        });

                        await _acquisitionService.ConnectAsync(settings, ct).ConfigureAwait(false);
                        if (settings.UseSimulator)
                        {
                            _dispatcher.Invoke(() => SimulatorCycleCount = 1);
                            _acquisitionService.SetSimulatorCycleCount(1);
                        }

                        _acquisitionService.StartMonitoring();
                        lastLoggedError = null;

                        var modeName = settings.UseSimulator ? "模拟PLC" : $"信捷PLC ({settings.IpAddress}:{settings.Port})";
                        _dispatcher.Invoke(() =>
                        {
                            ReconnectCountdownSeconds = 0;
                            UpdatePlotAxisTitles(settings);
                            SetStatusMessage(
                                $"已自动连接 {modeName}，正在监听触发 ({settings.TriggerAddress})",
                                UiMessageSeverity.Info);
                            AppendLog($"已自动连接 {modeName} 并自动开启监听 ({settings.TriggerAddress})。");
                        });
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        reconnectPending = true;
                        _acquisitionService.Diagnostics.RecordReconnect();
                        _dispatcher.Invoke(() =>
                        {
                            AcquisitionState = AcquisitionState.Error;
                            ReconnectCountdownSeconds = ReconnectDelaySeconds;
                            SetStatusMessage(
                                settings.UseSimulator
                                    ? $"模拟PLC启动异常: {ex.Message}"
                                    : $"等待 PLC {settings.IpAddress}:{settings.Port} 上线，正在自动重连...",
                                UiMessageSeverity.Error);

                            if (!string.Equals(lastLoggedError, ex.Message, StringComparison.Ordinal))
                            {
                                lastLoggedError = ex.Message;
                                AppendLog(
                                    $"自动连接未就绪，将在后台自动重试: {ex.Message}",
                                    UiMessageSeverity.Warning);
                            }
                        });
                    }
                    finally
                    {
                        _connectionLifecycleLock.Release();
                    }
                }
            }

            try
            {
                if (reconnectPending)
                {
                    await WaitForReconnectAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await WaitForNextSupervisorCheckAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task WaitForNextSupervisorCheckAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(ReconnectDelaySeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (_acquisitionService.State == AcquisitionState.Error)
            {
                await WaitForReconnectAsync(ct).ConfigureAwait(false);
                return;
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var delay = remaining > TimeSpan.FromMilliseconds(200)
                ? TimeSpan.FromMilliseconds(200)
                : remaining;
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private async Task WaitForReconnectAsync(CancellationToken ct)
    {
        for (var remaining = ReconnectDelaySeconds; remaining > 0; remaining--)
        {
            _dispatcher.Invoke(() => ReconnectCountdownSeconds = remaining);
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }

        _dispatcher.Invoke(() => ReconnectCountdownSeconds = 0);
    }

    [RelayCommand(CanExecute = nameof(CanUseSimulatorTrigger))]
    private void SimTriggerOn()
    {
        _acquisitionService.SetSimulatorTrigger(1);
        AppendLog($"[模拟PLC] 已设置触发地址 {TriggerChannel.AddressText} = 1 (当前次数 {CycleCountChannel.AddressText}={SimulatorCycleCount})");
    }

    [RelayCommand(CanExecute = nameof(CanUseSimulatorTrigger))]
    private void SimTriggerOff()
    {
        _acquisitionService.SetSimulatorTrigger(0);
        AppendLog($"[模拟PLC] 已设置触发地址 {TriggerChannel.AddressText} = 0");
    }

    [RelayCommand(CanExecute = nameof(CanUseSimulatorTrigger))]
    private void SimNextCycle()
    {
        SimulatorCycleCount++;
        _acquisitionService.SetSimulatorCycleCount(SimulatorCycleCount);
        AppendLog($"[模拟PLC] 已切换次数地址 {CycleCountChannel.AddressText} = {SimulatorCycleCount}");
    }

    [RelayCommand(CanExecute = nameof(CanRunAutoSimulation))]
    private async Task RunAutoSimulationAsync()
    {
        _suppressSimulatorAutoSwitch = true;
        try
        {
            UseSimulator = true;
        }
        finally
        {
            _suppressSimulatorAutoSwitch = false;
        }

        if (!TryBuildSettings(out var settings, out var error))
        {
            _dialogService.ShowError("参数校验失败", error!);
            return;
        }

        try
        {
            await StopAutoConnectionSupervisorAsync().ConfigureAwait(false);
            await _connectionLifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _repository.SaveSettingsAsync(settings).ConfigureAwait(false);
                _savedSettings = settings.Clone();

                if (!_acquisitionService.IsConnected || !_acquisitionService.IsSimulatorActive)
                {
                    await _acquisitionService.ConnectAsync(settings).ConfigureAwait(false);
                }
                else
                {
                    _acquisitionService.UpdateSettings(settings);
                }

                if (_acquisitionService.State == AcquisitionState.ConnectedIdle)
                {
                    _acquisitionService.StartMonitoring();
                }

                _acquisitionService.ResetSessionTracking();
                _dispatcher.Invoke(() =>
                {
                    UpdatePlotAxisTitles(settings);
                    SimulatorCycleCount = 1;
                    SetStatusMessage(
                        "正在执行 3 次自动仿真测试 (区间 20 < 距离 < 440)...",
                        UiMessageSeverity.Info);
                    AppendLog("[自动仿真] 已启动 3 次往复采集演示：依次模拟次数=1→2→3，并在结束后自动保存数据。");
                });
                _acquisitionService.StartSimulatorAutoSweep(totalCycles: 3);
            }
            finally
            {
                _connectionLifecycleLock.Release();
            }

            StartAutoConnectionSupervisor();
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                SetStatusMessage($"自动仿真启动失败: {ex.Message}", UiMessageSeverity.Error);
                _dialogService.ShowError("自动仿真失败", ex.Message);
                StartAutoConnectionSupervisor();
            }).ConfigureAwait(false);
        }
    }

    private bool CanRunAutoSimulation() => AcquisitionState != AcquisitionState.Acquiring;

    private bool CanUseSimulatorTrigger() =>
        UseSimulator && AcquisitionState is AcquisitionState.ConnectedIdle or AcquisitionState.MonitoringTrigger or AcquisitionState.Acquiring;

    [RelayCommand(CanExecute = nameof(CanStartScaleWeightReading))]
    private async Task WeighDustAsync()
    {
        await CaptureWeightAsync(
            WeighStep1Label,
            val => DustWeight = val,
            source => DustWeightSourceText = source);
    }

    [RelayCommand(CanExecute = nameof(CanStartScaleWeightReading))]
    private async Task WeighBinEmptyAsync()
    {
        await CaptureWeightAsync(
            WeighStep2Label,
            val => BinEmptyWeight = val,
            source => BinEmptyWeightSourceText = source);
    }

    [RelayCommand(CanExecute = nameof(CanStartScaleWeightReading))]
    private async Task WeighBinAfterAsync()
    {
        await CaptureWeightAsync(
            WeighStep3Label,
            val => BinAfterWeight = val,
            source => BinAfterWeightSourceText = source);
    }

    private async Task CaptureWeightAsync(
        string stepLabel,
        Action<float> applyValue,
        Action<string> applySource)
    {
        // 三重读取入口共用同一把状态锁：无论点击哪个按钮或使用快捷键，读取进行中一律忽略后续请求。
        if (IsReadingScaleWeight)
        {
            return;
        }

        IsReadingScaleWeight = true;
        try
        {
            try
            {
                if (_scaleReader is null)
                {
                    throw new InvalidOperationException("串口电子秤服务未初始化。");
                }

                if (!_scaleReader.IsConnected)
                {
                    await _scaleReader.ConnectAsync(ScalePortName, ScaleBaudRate).ConfigureAwait(false);
                }

                var weight = (float)Math.Round(
                    await _scaleReader.ReadWeightAsync(ScaleCaptureMilliseconds).ConfigureAwait(false),
                    2);
                // 称重卡片不展示串口来源信息：读取成功后清空来源文本（界面为空时自动折叠该行）。
                var source = string.Empty;

                // 串口读取的续体运行在线程池线程上，界面绑定集合（日志等）必须在调度程序线程更新。
                await _dispatcher.InvokeAsync(() =>
                {
                    _suppressWeightSourceUpdate = true;
                    try
                    {
                        applyValue(weight);
                        applySource(source);
                    }
                    finally
                    {
                        _suppressWeightSourceUpdate = false;
                    }

                    SetStatusMessage(
                        $"{stepLabel}已记录: {weight:F2} g（有效灰尘 {EffectiveDustWeight:F2} g，吸灰率 {DustAbilityPercent:F2}%）",
                        UiMessageSeverity.Info);
                    AppendLog($"[称重] {stepLabel}: {weight:F2} g");
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    SetStatusMessage($"{stepLabel}读取失败: {ex.Message}", UiMessageSeverity.Error);
                    AppendLog($"[称重] {stepLabel}失败: {ex.Message}", UiMessageSeverity.Error);
                    _dialogService.ShowError("串口称重失败", $"{stepLabel}读取电子秤串口失败: {ex.Message}");
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => IsReadingScaleWeight = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void ResetZoom()
    {
        PressurePlotModel.ResetAllAxes();
        PowerPlotModel.ResetAllAxes();

        PressurePlotModel.InvalidatePlot(false);
        PowerPlotModel.InvalidatePlot(false);
    }

    [RelayCommand]
    private void ClearCharts()
    {
        var (clearedCurveCount, clearedPointCount) = ClearChartsState();
        SetStatusMessage(
            $"已清空曲线视图：{clearedCurveCount} 条曲线，{clearedPointCount} 个采样点",
            UiMessageSeverity.Info);
        AppendLog(
            $"已清空曲线视图，移除 {clearedCurveCount} 条曲线和 {clearedPointCount} 个采样点。",
            UiMessageSeverity.Info);
    }

    private (int ClearedCurveCount, int ClearedPointCount) ClearChartsState()
    {
        Interlocked.Increment(ref _displayResetVersion);
        var clearedPointCount = _activeSamples.Count;
        var clearedCurveCount = ActiveCurveCount;
        _acquisitionService.ResetSessionTracking();
        _lastCompletedDbSessionId = null;
        _lastCompletedSessionSummary = null;
        ClearPlotData();
        _activeSamples.Clear();
        ResetEnergyCalculationCache();
        RecentSamples.Clear();
        CollectedSampleCount = 0;
        UnitEnergyConsumption = 0f;
        MeasuredSpeedMetersPerSecond = null;
        CurrentCycleNumber = 0;
        ActiveCurveCount = 0;
        TargetCycleCount = 0;
        CompletedCycleCount = 0;
        LoadedHistorySessionId = null;
        CurrentSessionTitle = "已清空视图";
        return (clearedCurveCount, clearedPointCount);
    }

    [RelayCommand(CanExecute = nameof(CanExportCurrent))]
    private async Task ExportExcelAsync()
    {
        await ExportSessionInternalAsync(_activeSessionSummary, _activeSamples.ToList(), isPdf: false);
    }

    [RelayCommand(CanExecute = nameof(CanExportCurrent))]
    private async Task ExportPdfAsync()
    {
        await ExportSessionInternalAsync(_activeSessionSummary, _activeSamples.ToList(), isPdf: true);
    }

    private bool CanExportCurrent() => CollectedSampleCount > 0;

    [RelayCommand(CanExecute = nameof(CanRefreshHistory))]
    private async Task RefreshHistoryAsync()
    {
        IsRefreshingHistory = true;
        try
        {
            await RefreshHistoryCoreAsync();
            var message = $"历史记录已刷新，共 {HistorySessions.Count} 条。";
            SetStatusMessage(message, UiMessageSeverity.Info);
            AppendLog(message);
        }
        catch (Exception ex)
        {
            var message = $"刷新历史记录失败: {ex.Message}";
            SetStatusMessage(message, UiMessageSeverity.Error);
            AppendLog(message, UiMessageSeverity.Error);
            _dialogService.ShowError("刷新失败", ex.Message);
        }
        finally
        {
            IsRefreshingHistory = false;
        }
    }

    private bool CanRefreshHistory() => !IsRefreshingHistory;

    [RelayCommand]
    private void OpenHistoryData() => _dialogService.ShowHistoryData();

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private async Task LoadHistorySessionAsync()
    {
        if (SelectedHistorySession is not null)
        {
            await LoadHistorySessionByIdAsync(SelectedHistorySession.Id);
        }
    }

    /// <summary>加载历史会话到主界面曲线；返回是否实际加载成功。</summary>
    public async Task<bool> LoadHistorySessionByIdAsync(int sessionId)
    {
        var (session, samples) = await _repository.GetSessionSamplesAsync(sessionId);
        if (session is null)
        {
            return false;
        }

        LoadSamplesIntoCharts(session, samples);
        LoadedHistorySessionId = session.Id;
        SetStatusMessage($"已加载历史记录: {session.SessionName} ({samples.Count} 点)", UiMessageSeverity.Info);
        AppendLog($"已加载历史测试 [{session.SessionName}]，共 {samples.Count} 个数据点。");
        return true;
    }

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private async Task ExportHistoryExcelAsync()
    {
        if (SelectedHistorySession is not null)
        {
            await ExportHistorySessionByIdAsync(SelectedHistorySession.Id);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private async Task ExportHistoryPdfAsync()
    {
        if (SelectedHistorySession is not null)
        {
            await ExportHistorySessionByIdAsync(SelectedHistorySession.Id, isPdf: true);
        }
    }

    /// <summary>导出历史会话为 Excel 或 PDF 报表；返回是否实际完成导出（失败返回 false）。</summary>
    public async Task<bool> ExportHistorySessionByIdAsync(int sessionId, bool isPdf = false)
    {
        var (session, samples) = await _repository.GetSessionSamplesAsync(sessionId);
        return session is not null
            && await ExportSessionInternalAsync(session, samples, isPdf);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private async Task DeleteHistorySessionAsync()
    {
        if (SelectedHistorySession is not null)
        {
            await DeleteHistorySessionByIdAsync(
                SelectedHistorySession.Id,
                SelectedHistorySession.SessionName);
        }
    }

    /// <summary>删除单条历史会话；返回是否经用户确认并完成删除。</summary>
    public async Task<bool> DeleteHistorySessionByIdAsync(int sessionId, string? sessionName = null)
    {
        if (!_dialogService.Confirm(
                "确认删除",
                $"确定要删除历史测试“{sessionName ?? $"ID={sessionId}"}”及其所有采集点吗？"))
        {
            return false;
        }

        if (LoadedHistorySessionId == sessionId)
        {
            LoadedHistorySessionId = null;
        }

        await _repository.DeleteSessionAsync(sessionId);
        await RefreshHistoryCoreAsync();
        AppendLog($"已删除历史测试记录 (ID={sessionId})。");
        return true;
    }

    /// <summary>批量删除历史会话，仅弹出一次确认框；返回实际删除的条数。</summary>
    public async Task<int> DeleteHistorySessionsAsync(IReadOnlyList<int> sessionIds)
    {
        var ids = sessionIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return 0;
        }

        var caption = ids.Count == 1 ? "ID=" + ids[0] : $"共 {ids.Count} 条记录";
        if (!_dialogService.Confirm(
                "确认批量删除",
                $"确定要删除历史测试（{caption}）及其所有采集点吗？此操作不可撤销。"))
        {
            return 0;
        }

        foreach (var id in ids)
        {
            if (LoadedHistorySessionId == id)
            {
                LoadedHistorySessionId = null;
            }

            await _repository.DeleteSessionAsync(id);
        }

        await RefreshHistoryCoreAsync();
        AppendLog($"已批量删除 {ids.Count} 条历史测试记录。");
        return ids.Count;
    }

    [RelayCommand(CanExecute = nameof(CanAddCurrentTrial))]
    private void AddCurrentTrial()
    {
        if (!IsWeighingComplete)
        {
            return;
        }

        EvaluationTrials.Add(new EvaluationTrialItem(
            Index: EvaluationTrials.Count + 1,
            SourceName: string.IsNullOrWhiteSpace(CurrentSessionTitle) || CurrentSessionTitle == "暂无测试数据"
                ? $"当前称重 ({TestModeDisplayName})"
                : CurrentSessionTitle,
            Mode: TestMode,
            DustAbilityPercent: DustAbilityPercent));
        NotifyMultiTrialChanged();
    }

    private bool CanAddCurrentTrial() => IsWeighingComplete;

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private void AddSelectedHistoryTrial()
    {
        if (SelectedHistorySession is not null)
        {
            AddHistoryTrial(SelectedHistorySession);
        }
    }

    public void AddHistoryTrial(TestSessionSummary session)
    {
        if (session.TestMode != TestMode)
        {
            TestMode = session.TestMode;
        }

        EvaluationTrials.Add(new EvaluationTrialItem(
            Index: EvaluationTrials.Count + 1,
            SourceName: session.SessionName,
            Mode: session.TestMode,
            DustAbilityPercent: session.DustAbilityPercent));
        NotifyMultiTrialChanged();
    }

    [RelayCommand(CanExecute = nameof(HasEvaluationTrials))]
    private void ClearEvaluationTrials()
    {
        EvaluationTrials.Clear();
        NotifyMultiTrialChanged();
    }

    private void NotifyMultiTrialChanged()
    {
        OnPropertyChanged(nameof(HasEvaluationTrials));
        OnPropertyChanged(nameof(MultiTrialEvaluation));
        OnPropertyChanged(nameof(MultiTrialStatusBadge));
        ClearEvaluationTrialsCommand.NotifyCanExecuteChanged();
    }

    private bool HasSelectedHistory() => SelectedHistorySession is not null;

    private async Task TryRecordReportExportAsync(
        TestSessionSummary summary,
        ReportHeaderInfo reportHeader,
        string filePath,
        string formatName)
    {
        try
        {
            var sessionId = summary.Id > 0 ? summary.Id : _activeDbSessionId ?? 0;
            var testNumber = reportHeader.EffectiveTestNumberChinese(summary.SessionName);
            await _repository.AddReportExportAsync(new ReportExportRecord(
                sessionId,
                summary.SessionName,
                filePath,
                formatName,
                DateTime.Now,
                testNumber)).ConfigureAwait(false);
            AppFileLog.Info("EXPORT", $"报表导出: sessionId={sessionId}, session={summary.SessionName}, testNumber={testNumber}, format={formatName}, file={filePath}");
        }
        catch (Exception ex)
        {
            AppendLog($"记录报表导出记录失败: {ex.Message}", UiMessageSeverity.Warning);
        }
    }

    private async Task<bool> ExportSessionInternalAsync(
        TestSessionSummary? session,
        IReadOnlyList<MeasurementSample> samples,
        bool isPdf)
    {
        var validSamples = samples.Where(s => s.IsInPositionRange).ToList();
        if (validSamples.Count == 0)
        {
            _dialogService.ShowInfo(
                "提示",
                samples.Count == 0
                    ? "当前没有可导出的数据。"
                    : "当前没有有效区间内（曲线有效）的数据可导出。");
            return false;
        }

        var summary = ApplyCurrentProfileToSummary(
            session ?? BuildFallbackSummary(validSamples.Count));
        var reportHeader = new ReportHeaderInfo(
            ReportCompanyNameChinese,
            ReportCompanyNameEnglish,
            ReportProductNumber,
            ReportProductName,
            ReportOperator,
            ReportTestNumberChinese,
            ReportTestNumberEnglish,
            ReportDepartmentChinese,
            ReportDepartmentEnglish);
        var filePath = DataExportService.CreateUniqueReportPath(
            ResolveReportOutputDirectory(),
            DateTime.Now,
            isPdf ? ".pdf" : ".xlsx");
        var formatName = isPdf ? "PDF" : "Excel";

        try
        {
            if (isPdf)
            {
                await _exportService.ExportToPdfAsync(filePath, summary, validSamples, headerInfo: reportHeader);
            }
            else
            {
                await _exportService.ExportToExcelAsync(
                    filePath,
                    summary,
                    validSamples,
                    templateFilePath: ResolveReportTemplatePath(),
                    headerInfo: reportHeader);
            }

            await TryRecordReportExportAsync(summary, reportHeader, filePath, formatName).ConfigureAwait(false);
            SetStatusMessage(
                $"已导出 {validSamples.Count} 条有效区间内数据至 {filePath}",
                UiMessageSeverity.Info);
            AppendLog($"{formatName} 报表导出成功: {filePath}");
            if (OpenReportAfterExport)
            {
                try
                {
                    _dialogService.OpenFile(filePath);
                }
                catch (Exception ex)
                {
                    SetStatusMessage(
                        $"报表已生成，但无法自动打开: {ex.Message}",
                        UiMessageSeverity.Warning);
                    AppendLog(
                        $"报表已生成 ({filePath})，自动打开失败: {ex.Message}",
                        UiMessageSeverity.Warning);
                }
            }
            else
            {
                _dialogService.ShowInfo(
                    "导出成功",
                    $"{formatName} 报表已导出，共 {validSamples.Count} 条有效区间内数据！\n路径: {filePath}");
            }

            return true;
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("导出失败", $"导出文件时发生错误: {ex.Message}");
            return false;
        }
    }

    private TestSessionSummary BuildFallbackSummary(int count) => new(
        Id: 0,
        SessionName: $"能效测试_{DateTime.Now:yyyyMMdd_HHmmss}",
        StartTime: _activeSamples.FirstOrDefault()?.Timestamp ?? DateTime.Now,
        EndTime: _activeSamples.LastOrDefault()?.Timestamp ?? DateTime.Now,
        SampleIntervalMs: SampleIntervalMs,
        PlcIp: IpAddress,
        PlcPort: Port,
        TriggerAddress: TriggerChannel.AddressText,
        CycleCountAddress: CycleCountChannel.AddressText,
        DistanceAddress: DistanceChannel.AddressText,
        PressureAddress: PressureChannel.AddressText,
        VoltageAddress: VoltageChannel.AddressText,
        CurrentAddress: CurrentChannel.AddressText,
        PowerAddress: PowerChannel.AddressText,
        SampleCount: count,
        TargetCycleCount: TargetCycleCount,
        CompletedCycleCount: CompletedCycleCount,
        ScaleAddress: $"串口:{ScalePortName}",
        StartPositionAddress: StartPositionChannel.AddressText,
        EndPositionAddress: EndPositionChannel.AddressText,
        DustWeight: DustWeight,
        BinEmptyWeight: BinEmptyWeight,
        BinAfterWeight: BinAfterWeight,
        TestMode: TestMode,
        BrushWidthMillimeters: BrushWidthMillimeters,
        CreviceLengthMeters: CreviceLengthMeters);

    private TestSessionSummary ApplyCurrentProfileToSummary(TestSessionSummary summary)
    {
        var isCurrentSession =
            summary.Id == 0 ||
            summary.Id == _activeDbSessionId ||
            summary.Id == _lastCompletedDbSessionId;
        return isCurrentSession
            ? summary with
            {
                DustWeight = DustWeight,
                BinEmptyWeight = BinEmptyWeight,
                BinAfterWeight = BinAfterWeight,
                TestMode = TestMode,
                BrushWidthMillimeters = BrushWidthMillimeters,
                CreviceLengthMeters = CreviceLengthMeters
            }
            : summary;
    }

    private string ResolveReportOutputDirectory()
    {
        var path = string.IsNullOrWhiteSpace(ReportOutputDirectory)
            ? ReportOutputDefaults.DefaultDirectory
            : ReportOutputDirectory.Trim();
        return Path.IsPathRooted(path)
            ? path
            : Path.Combine(AppContext.BaseDirectory, path);
    }

    private string? ResolveReportTemplatePath()
    {
        var fileName = string.IsNullOrWhiteSpace(ReportTemplateFileName)
            ? "Report.xlsx"
            : ReportTemplateFileName.Trim();
        if (Path.IsPathRooted(fileName))
        {
            return File.Exists(fileName) ? fileName : throw new FileNotFoundException(
                $"未找到配置的 Excel 报表模板: {fileName}",
                fileName);
        }

        var candidates = new[]
        {
            Path.Combine(ResolveDataLayout().TemplatesDirectory, fileName),
            Path.Combine(ResolveReportOutputDirectory(), fileName),
            Path.Combine(AppContext.BaseDirectory, fileName),
            Path.Combine(AppContext.BaseDirectory, "Templates", fileName)
        };
        var existing = candidates.FirstOrDefault(File.Exists);
        if (existing is not null || string.Equals(fileName, "Report.xlsx", StringComparison.OrdinalIgnoreCase))
        {
            return existing;
        }

        throw new FileNotFoundException($"未找到配置的 Excel 报表模板: {fileName}", fileName);
    }

    private void OnAcquisitionStateChanged(object? sender, AcquisitionState state)
    {
        _dispatcher.Invoke(() =>
        {
            AcquisitionState = state;
            if (state == AcquisitionState.Error)
            {
                ReconnectCountdownSeconds = ReconnectDelaySeconds;
            }
            else if (state != AcquisitionState.Disconnected)
            {
                ReconnectCountdownSeconds = 0;
            }
        });
    }

    private void OnTriggerValueUpdated(object? sender, int value)
    {
        lock (_uiRefreshSync)
        {
            _pendingTriggerValue = value;
        }

        ScheduleUiRefresh();
    }

    private void OnLiveReadingsReceived(object? sender, LiveReadingsEventArgs e)
    {
        // 高频（20 ms）数据只更新线程安全快照，由合并后的 UI 刷新统一应用到界面。
        lock (_uiRefreshSync)
        {
            _pendingLiveReadings = e;
        }

        ScheduleUiRefresh();
    }

    private void StartRawSampleTrace(DateTime sessionStartTime)
    {
        try
        {
            var sessionName = _activeSessionSummary?.SessionName
                ?? $"能效测试_{sessionStartTime:yyyyMMdd_HHmmss}";
            var path = _rawSampleRecorder.Start(sessionName, ResolveDataLayout().RootDirectory);
            AppendLog($"原始 20 ms 采样留痕: {path}");
        }
        catch (Exception ex)
        {
            AppendLog($"开启原始采样留痕失败: {ex.Message}", UiMessageSeverity.Warning);
        }
    }

    private void OnSessionStarted(object? sender, AcquisitionSessionStartedEventArgs e)
    {
        StartRawSampleTrace(e.StartTime);
        _dispatcher.Invoke(() =>
        {
            Interlocked.Increment(ref _displayResetVersion);
            _activeSamples.Clear();
            ResetEnergyCalculationCache();
            RecentSamples.Clear();
            ClearPlotData();
            CollectedSampleCount = 0;
            CurrentCycleNumber = e.TargetCycleCount;
            ActiveCurveCount = 0;
            LoadedHistorySessionId = null;
            TargetCycleCount = e.TargetCycleCount;
            CompletedCycleCount = 0;
            SetStatusMessage(
                $"检测到触发信号，开始第 {e.TargetCycleCount} 次采集",
                UiMessageSeverity.Info);
        });

        QueuePersistence(() => HandleSessionStartedAsync(e));
    }

    private void OnSessionResumed(object? sender, AcquisitionSessionStartedEventArgs e)
    {
        StartRawSampleTrace(e.StartTime);
        _dispatcher.Invoke(() =>
        {
            CurrentCycleNumber = e.TargetCycleCount;
            TargetCycleCount = Math.Max(TargetCycleCount, e.TargetCycleCount);
            LoadedHistorySessionId = null;
            SetStatusMessage(
                $"继续叠加第 {e.TargetCycleCount} 次曲线",
                UiMessageSeverity.Info);
        });

        QueuePersistence(() => HandleSessionResumedAsync(e));
    }

    private async Task HandleSessionStartedAsync(AcquisitionSessionStartedEventArgs e)
    {
        try
        {
            _pendingDbBatch.Clear();
            ProgramInfoPositions programInfo;
            try
            {
                programInfo = await _acquisitionService
                    .ReadProgramPositionsAsync(e.SettingsSnapshot)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _dispatcher.Invoke(() =>
                    AppendLog($"读取撒灰/压灰程序信息失败，将按 0 填充: {ex.Message}", UiMessageSeverity.Warning));
                programInfo = ProgramInfoPositions.Empty;
            }

            var created = await _repository.CreateSessionAsync(
                e.StartTime,
                e.SettingsSnapshot,
                e.TargetCycleCount,
                DustWeight,
                BinEmptyWeight,
                BinAfterWeight,
                programInfo).ConfigureAwait(false);
            _activeDbSessionId = created.Id;
            _lastCompletedDbSessionId = created.Id;
            _activeSessionSummary = created;
            _lastCompletedSessionSummary = created;

            _dispatcher.Invoke(() =>
            {
                CurrentSessionTitle = created.SessionName;
                AppendLog(
                    $"检测到 {e.SettingsSnapshot.TriggerAddress}=1，开始新测试 [{created.SessionName}]（{e.SettingsSnapshot.CycleCountAddress}={e.TargetCycleCount}）。");
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
                AppendLog($"创建测试会话记录失败: {ex.Message}", UiMessageSeverity.Error));
        }
    }

    private async Task HandleSessionResumedAsync(AcquisitionSessionStartedEventArgs e)
    {
        try
        {
            _pendingDbBatch.Clear();
            if (_lastCompletedDbSessionId is int sessionId)
            {
                await _repository.ReopenSessionAsync(sessionId, e.TargetCycleCount).ConfigureAwait(false);
                _activeDbSessionId = sessionId;
                _activeSessionSummary = _lastCompletedSessionSummary;
                _dispatcher.Invoke(() =>
                    AppendLog($"检测到 {e.SettingsSnapshot.CycleCountAddress}={e.TargetCycleCount}，在当前图表继续叠加第 {e.TargetCycleCount} 次曲线。"));
            }
            else
            {
                await HandleSessionStartedAsync(e).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
                AppendLog($"恢复测试会话记录失败: {ex.Message}", UiMessageSeverity.Error));
        }
    }

    private void OnCycleStarted(object? sender, AcquisitionCycleStartedEventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            CurrentCycleNumber = e.CycleNumber;
            TargetCycleCount = Math.Max(TargetCycleCount, e.CycleNumber);
            SetStatusMessage(
                $"正在采集第 {e.CycleNumber} 次曲线 (同图共 {Math.Max(ActiveCurveCount, 1)} 条)",
                UiMessageSeverity.Info);
            AppendLog($"开始采集第 {e.CycleNumber} 次曲线。");
        });
    }

    private void OnCycleCompleted(object? sender, AcquisitionCycleCompletedEventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            CompletedCycleCount++;
            if (_activeSessionSummary is not null)
            {
                _activeSessionSummary = _activeSessionSummary with
                {
                    CompletedCycleCount = CompletedCycleCount,
                    TargetCycleCount = Math.Max(_activeSessionSummary.TargetCycleCount, e.CycleNumber)
                };
            }
            AppendLog(
                $"第 {e.CycleNumber} 次曲线采集完成，本次 {e.SamplesInCycle} 点，累计 {e.TotalSampleCount} 点。");
            InvalidateAllPlots();
        });
    }

    private void OnDisplaySampleReceived(object? sender, MeasurementSample sample)
    {
        _rawSampleRecorder.Append(sample);
        lock (_uiRefreshSync)
        {
            _pendingDisplaySamples.Enqueue(sample);
        }

        ScheduleUiRefresh();
    }

    /// <summary>
    /// 20 ms 高频事件（触发值、实时读数、曲线显示点）只写线程安全快照，并最多挂起一个 UI 刷新任务，
    /// 保证 Dispatcher 队列不会随采集频率堆积，UI 线程始终能处理输入与渲染。
    /// </summary>
    private void ScheduleUiRefresh()
    {
        lock (_uiRefreshSync)
        {
            if (_uiRefreshScheduled)
            {
                return;
            }

            _uiRefreshScheduled = true;
        }

        _dispatcher.Invoke(DrainUiRefresh);
    }

    private void DrainUiRefresh()
    {
        List<MeasurementSample> displayBatch;
        LiveReadingsEventArgs? live;
        int? triggerValue;
        lock (_uiRefreshSync)
        {
            displayBatch = _pendingDisplaySamples.Count > 0
                ? new List<MeasurementSample>(_pendingDisplaySamples)
                : new List<MeasurementSample>();
            _pendingDisplaySamples.Clear();
            live = _pendingLiveReadings;
            _pendingLiveReadings = null;
            triggerValue = _pendingTriggerValue;
            _pendingTriggerValue = null;
            _uiRefreshScheduled = false;
        }

        if (_isDisposed)
        {
            return;
        }

        // 采集诊断摘要按 500 ms 限频刷新，避免在高频刷新里重复计算百分位。
        var diagTick = Environment.TickCount64;
        if (diagTick - _lastDiagnosticsRefreshTick >= 500)
        {
            _lastDiagnosticsRefreshTick = diagTick;
            AcquisitionDiagnosticsText = "采集诊断: " + _acquisitionService.Diagnostics.Snapshot().ToShortText();
        }

        if (triggerValue is int value)
        {
            CurrentTriggerValue = value;
            LastDataReceivedAt = DateTime.Now;
        }

        if (live is not null && LoadedHistorySessionId is null)
        {
            // 待机监听时也实时刷新主页 6 个参数卡片；曲线、采样点与统计仍只在 SampleReceived 中更新。
            LatestDistance = live.Distance;
            LatestPressure = live.Pressure;
            LatestVoltage = live.Voltage;
            LatestCurrent = live.Current;
            LatestPower = live.Power;
            LatestStartPosition = live.StartPosition;
            LatestEndPosition = live.EndPosition;
            LatestInPositionRange = live.IsInPositionRange;
            if (_scaleReader?.LatestWeight is { } weight && weight > 0f)
            {
                LatestScaleWeight = weight;
            }
        }

        if (displayBatch.Count == 0 || LoadedHistorySessionId is not null)
        {
            return;
        }

        var added = false;
        foreach (var sample in displayBatch)
        {
            if (!sample.IsInPositionRange)
            {
                continue;
            }

            // 实时曲线点按 20 ms 采样流全部加入（不进入样本列表、不落库、不计入表格/统计），
            // 但重绘按 LivePlotRefreshIntervalMs 限频合并，避免 OxyPlot 高频渲染把 UI 线程压死。
            AddSampleToPlots(sample);
            added = true;
        }

        if (!added)
        {
            return;
        }

        ActiveCurveCount = _pressureSeriesByCycle.Count;
        var now = Environment.TickCount64;
        if (now - _lastPlotInvalidateTick < LivePlotRefreshIntervalMs)
        {
            return;
        }

        _lastPlotInvalidateTick = now;
        InvalidateAllPlots();
    }

    private void OnSampleReceived(object? sender, MeasurementSample sample)
    {
        // 秤值已由采集服务在每个 20 ms 原始采样时刻随样本携带（ScaleWeightProvider），
        // 这里不再用轮次发布时刻的“最新秤值”覆盖，避免时间错配。
        var sampleWithSerialScale = sample;
        QueuePersistence(() => PersistSampleBufferedAsync(sampleWithSerialScale));

        _dispatcher.Invoke(() =>
        {
            _activeSamples.Add(sampleWithSerialScale);
            RegisterSampleForEnergyCalculation(sampleWithSerialScale);
            RecentSamples.Insert(0, sampleWithSerialScale);
            if (RecentSamples.Count > 200)
            {
                RecentSamples.RemoveAt(RecentSamples.Count - 1);
            }

            LatestDistance = sampleWithSerialScale.Distance;
            LatestPressure = sampleWithSerialScale.Pressure;
            LatestVoltage = sampleWithSerialScale.Voltage;
            LatestCurrent = sampleWithSerialScale.Current;
            LatestPower = sampleWithSerialScale.Power;
            LatestScaleWeight = sampleWithSerialScale.ScaleWeight;
            LatestStartPosition = sampleWithSerialScale.StartPosition;
            LatestEndPosition = sampleWithSerialScale.EndPosition;
            LatestInPositionRange = sampleWithSerialScale.IsInPositionRange;
            LastDataReceivedAt = sampleWithSerialScale.Timestamp;
            CurrentCycleNumber = sampleWithSerialScale.CycleNumber;
            CollectedSampleCount = _activeSamples.Count;

            if (sampleWithSerialScale.IsInPositionRange)
            {
                // 曲线由 20 ms 实时显示流（OnDisplaySampleReceived）绘制；
                // 这里仅用 100 ms 表格样本刷新能效/速度统计。
                RecalculateUnitEnergyConsumption();
            }

            var directionText = sampleWithSerialScale.ForceDirection == ForceDirection.Unknown
                ? string.Empty
                : $"（{sampleWithSerialScale.ForceDirectionText}）";
            SetStatusMessage(
                sampleWithSerialScale.IsInPositionRange
                    ? $"正在采集第 {sampleWithSerialScale.CycleNumber} 次曲线{directionText} (同图共 {ActiveCurveCount} 条)"
                    : $"第 {sampleWithSerialScale.CycleNumber} 次等待有效采样点（当前距离 {PositionValueFormat.Format(sampleWithSerialScale.Distance, PositionDecimalPlaces)} mm，有效区间 {PositionValueFormat.Format(sampleWithSerialScale.StartPosition, PositionDecimalPlaces)}~{PositionValueFormat.Format(sampleWithSerialScale.EndPosition, PositionDecimalPlaces)} mm）",
                UiMessageSeverity.Info);
        });
    }

    private async Task PersistSampleBufferedAsync(MeasurementSample sample)
    {
        List<MeasurementSample>? toFlush = null;
        int? sessionId = null;

        try
        {
            if (_activeDbSessionId is null)
            {
                return;
            }

            _pendingDbBatch.Add(sample);
            if (_pendingDbBatch.Count >= PersistenceBatchSize)
            {
                toFlush = _pendingDbBatch.ToList();
                _pendingDbBatch.Clear();
                sessionId = _activeDbSessionId;
            }

            if (toFlush is not null && sessionId.HasValue)
            {
                await _repository.AddMeasurementBatchAsync(sessionId.Value, toFlush).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
                AppendLog($"写入数据库异常: {ex.Message}", UiMessageSeverity.Error));
        }
    }

    private void OnSessionCompleted(object? sender, AcquisitionSessionCompletedEventArgs e)
    {
        _rawSampleRecorder.Stop();
        var resetVersion = Volatile.Read(ref _displayResetVersion);
        QueuePersistence(() => HandleSessionCompletedAsync(e, resetVersion));
    }

    private async Task HandleSessionCompletedAsync(AcquisitionSessionCompletedEventArgs e, int resetVersion)
    {
        try
        {
            if (_activeDbSessionId is int sessionId)
            {
                if (_pendingDbBatch.Count > 0)
                {
                    var remaining = _pendingDbBatch.ToList();
                    _pendingDbBatch.Clear();
                    await _repository.AddMeasurementBatchAsync(sessionId, remaining).ConfigureAwait(false);
                }

                await _repository.CompleteSessionAsync(
                    sessionId,
                    e.EndTime,
                    (int)e.SampleCount,
                    e.CompletedCycleCount,
                    e.TargetCycleCount).ConfigureAwait(false);
                if (_activeSessionSummary is not null)
                {
                    _activeSessionSummary = _activeSessionSummary with
                    {
                        EndTime = e.EndTime,
                        SampleCount = (int)e.SampleCount,
                        TargetCycleCount = e.TargetCycleCount,
                        CompletedCycleCount = e.CompletedCycleCount
                    };
                    _lastCompletedSessionSummary = _activeSessionSummary;
                }
                _lastCompletedDbSessionId = sessionId;
                _activeDbSessionId = null;
            }

            await RefreshHistoryCoreAsync().ConfigureAwait(false);
            _dispatcher.Invoke(() =>
            {
                if (Volatile.Read(ref _displayResetVersion) != resetVersion)
                {
                    // 曲线已在会话保存期间被清空（例如手动清空），不再回填旧会话计数。
                    return;
                }

                CompletedCycleCount = e.CompletedCycleCount;
                TargetCycleCount = e.TargetCycleCount;
                SetStatusMessage(
                    $"本轮采集已保存：共 {ActiveCurveCount} 条曲线，{e.SampleCount} 点（继续监听下次触发）",
                    UiMessageSeverity.Info);
                AppendLog(
                    $"采集暂停/结束并已保存：当前共 {e.CompletedCycleCount} 次（{e.SampleCount} 点）。若次数递增将继续同图叠加；若次数重置将开启新测试。");
                AppendLog($"采集诊断: {_acquisitionService.Diagnostics.Snapshot().ToShortText()}");
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
                AppendLog($"完成会话保存失败: {ex.Message}", UiMessageSeverity.Error));
        }
    }

    private void OnErrorOccurred(object? sender, string message)
    {
        _dispatcher.Invoke(() =>
        {
            SetStatusMessage(message, UiMessageSeverity.Error);
            AppendLog(message, UiMessageSeverity.Error);
        });
    }

    private async Task RefreshHistoryCoreAsync()
    {
        var list = await _repository.GetRecentSessionsAsync(50).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() =>
        {
            HistorySessions.Clear();
            foreach (var item in list)
            {
                HistorySessions.Add(item);
            }
            RebuildVisibleHistorySessions();
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);
    }

    private void RebuildVisibleHistorySessions()
    {
        // 主页只展示最近 10 条历史记录，搜索/日期筛选/排序均在这 10 条内进行；
        // 完整历史记录通过独立的“历史数据”页面查看。
        IEnumerable<TestSessionSummary> items = HistorySessions
            .OrderByDescending(item => item.StartTime)
            .Take(MainHistoryMaxDisplayCount);
        var searchText = HistorySearchText.Trim();
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            items = items.Where(item =>
                item.SessionName.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                item.StartTime.ToString("yyyy-MM-dd HH:mm").Contains(searchText, StringComparison.OrdinalIgnoreCase));
        }

        var today = DateTime.Now.Date;
        items = SelectedHistoryDateFilter switch
        {
            "今天" => items.Where(item => item.StartTime.Date == today),
            "最近 7 天" => items.Where(item => item.StartTime.Date >= today.AddDays(-6)),
            "最近 30 天" => items.Where(item => item.StartTime.Date >= today.AddDays(-29)),
            _ => items
        };

        items = SelectedHistorySortOrder == "最早优先"
            ? items.OrderBy(item => item.StartTime)
            : items.OrderByDescending(item => item.StartTime);

        var filtered = items.ToList();
        var selectedId = SelectedHistorySession?.Id;
        VisibleHistorySessions.Clear();
        foreach (var item in filtered)
        {
            VisibleHistorySessions.Add(item);
        }

        SelectedHistorySession = selectedId is int id
            ? VisibleHistorySessions.FirstOrDefault(item => item.Id == id)
            : null;
        OnPropertyChanged(nameof(HasNoVisibleHistorySessions));
        OnPropertyChanged(nameof(HistoryResultCountText));
        OnPropertyChanged(nameof(HasMoreHistoryThanMainLimit));
        OnPropertyChanged(nameof(MainHistoryLimitHintText));
    }

    private void LoadSamplesIntoCharts(TestSessionSummary session, IReadOnlyList<MeasurementSample> samples)
    {
        _activeSessionSummary = session;
        _activeSamples.Clear();
        _activeSamples.AddRange(samples);
        RebuildEnergyCalculationCache(samples);

        RecentSamples.Clear();
        foreach (var s in samples.Reverse().Take(200))
        {
            RecentSamples.Add(s);
        }

        ClearPlotData();
        foreach (var s in samples)
        {
            AddSampleToPlots(s);
        }

        if (samples.Count > 0)
        {
            var last = samples[^1];
            LatestDistance = last.Distance;
            LatestPressure = last.Pressure;
            LatestVoltage = last.Voltage;
            LatestCurrent = last.Current;
            LatestPower = last.Power;
            LatestScaleWeight = last.ScaleWeight;
            LatestStartPosition = last.StartPosition;
            LatestEndPosition = last.EndPosition;
            LatestInPositionRange = last.IsInPositionRange;
        }

        CollectedSampleCount = samples.Count;
        ActiveCurveCount = _pressureSeriesByCycle.Count;
        TargetCycleCount = session.TargetCycleCount;
        CompletedCycleCount = session.CompletedCycleCount;
        CurrentCycleNumber = samples.Count == 0 ? 0 : samples[^1].CycleNumber;
        _suppressWeightPersistence = true;
        _suppressWeightSourceUpdate = true;
        try
        {
            TestMode = session.TestMode;
            BrushWidthMillimeters = session.BrushWidthMillimeters;
            CreviceLengthMeters = session.CreviceLengthMeters;
            DustWeight = session.DustWeight;
            BinEmptyWeight = session.BinEmptyWeight;
            BinAfterWeight = session.BinAfterWeight;
            DustWeightSourceText = session.DustWeight > 0f ? "历史记录" : "待录入";
            BinEmptyWeightSourceText = session.BinEmptyWeight > 0f ? "历史记录" : "待录入";
            BinAfterWeightSourceText = session.BinAfterWeight > 0f ? "历史记录" : "待录入";
        }
        finally
        {
            _suppressWeightSourceUpdate = false;
            _suppressWeightPersistence = false;
        }
        CurrentSessionTitle = $"{session.SessionName} (历史回放)";

        UpdatePlotAxisTitles(new AcquisitionSettings
        {
            DistanceAddress = session.DistanceAddress,
            PressureAddress = session.PressureAddress,
            VoltageAddress = session.VoltageAddress,
            CurrentAddress = session.CurrentAddress,
            PowerAddress = session.PowerAddress
        });

        ResetZoom();
        RecalculateUnitEnergyConsumption();
        InvalidateAllPlots();
    }

    private void NotifyWeighingStateChanged()
    {
        OnPropertyChanged(nameof(InitialDustWeight));
        OnPropertyChanged(nameof(FinalDustWeight));
        OnPropertyChanged(nameof(EffectiveDustWeight));
        OnPropertyChanged(nameof(DustAbilityPercent));
        OnPropertyChanged(nameof(IsDustWeightStepComplete));
        OnPropertyChanged(nameof(IsBinEmptyWeightStepComplete));
        OnPropertyChanged(nameof(IsBinAfterWeightStepComplete));
        OnPropertyChanged(nameof(IsWeighingComplete));
        OnPropertyChanged(nameof(IsDustWeightStepCurrent));
        OnPropertyChanged(nameof(IsBinEmptyWeightStepCurrent));
        OnPropertyChanged(nameof(IsBinAfterWeightStepCurrent));
        OnPropertyChanged(nameof(CompletedWeighingStepCount));
        OnPropertyChanged(nameof(WeighingProgressText));
        OnPropertyChanged(nameof(DustWeightStepSymbol));
        OnPropertyChanged(nameof(BinEmptyWeightStepSymbol));
        OnPropertyChanged(nameof(BinAfterWeightStepSymbol));
        OnPropertyChanged(nameof(DustWeightResultText));
        OnPropertyChanged(nameof(EffectiveDustWeightResultText));
        OnPropertyChanged(nameof(DustAbilityPercentResultText));
        OnPropertyChanged(nameof(UnitEnergyConsumptionResultText));
        OnPropertyChanged(nameof(StandardComplianceNotice));
        OnPropertyChanged(nameof(HasStandardComplianceNotice));
        AddCurrentTrialCommand.NotifyCanExecuteChanged();
    }

    private void ClearPlotData()
    {
        ClearChartHover();
        PressurePlotModel.Series.Clear();
        PowerPlotModel.Series.Clear();
        _pressureSeriesByCycle.Clear();
        _powerSeriesByCycle.Clear();
        SetLegendVisibility(PressurePlotModel, false);
        SetLegendVisibility(PowerPlotModel, false);
        InvalidateAllPlots();
    }

    private void AddSampleToPlots(MeasurementSample sample)
    {
        if (!sample.IsInPositionRange)
        {
            return;
        }

        // 曲线按「次数 + 施力方向」分组：同一次采集中的推力段与拉力段分别成线，避免跨方向连线。
        var seriesKey = (sample.CycleNumber, sample.ForceDirection);
        GetOrCreateCycleSeries(PressurePlotModel, _pressureSeriesByCycle, seriesKey, "压力", "N")
            .Points.Add(new DataPoint(sample.Distance, sample.Pressure));
        GetOrCreateCycleSeries(PowerPlotModel, _powerSeriesByCycle, seriesKey, "功率", "W")
            .Points.Add(new DataPoint(sample.Distance, sample.Power));
    }

    private static LineSeries GetOrCreateCycleSeries(
        PlotModel model,
        IDictionary<(int CycleNumber, ForceDirection Direction), LineSeries> seriesByCycle,
        (int CycleNumber, ForceDirection Direction) key,
        string metricName,
        string unit)
    {
        if (seriesByCycle.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var cycleNumber = Math.Max(1, key.CycleNumber);
        var color = CycleColors[(cycleNumber - 1) % CycleColors.Length];
        var directionSuffix = key.Direction switch
        {
            ForceDirection.Push => " · 推力",
            ForceDirection.Pull => " · 拉力",
            _ => string.Empty
        };
        var series = new LineSeries
        {
            Title = $"第 {cycleNumber} 次{directionSuffix}",
            Color = color,
            // 拉力段用虚线，与同色实线的推力段区分（同一次采集内同时存在推力/拉力时仍可分辨）。
            LineStyle = key.Direction == ForceDirection.Pull ? LineStyle.Dash : LineStyle.Solid,
            StrokeThickness = 2.0,
            // 20 ms 实时曲线点数很密，不绘制数据点标记以大幅降低 OxyPlot 渲染开销。
            MarkerType = MarkerType.None,
            MarkerSize = 0,
            CanTrackerInterpolatePoints = false,
            TrackerFormatString = $"{{0}}\n距离: {{2:F2}} mm\n{metricName}: {{4:F2}} {unit}"
        };

        model.Series.Add(series);
        SetLegendVisibility(model, model.Series.Count > 1);
        seriesByCycle.Add(key, series);
        return series;
    }

    private static void SetLegendVisibility(PlotModel model, bool isVisible)
    {
        model.IsLegendVisible = isVisible;
        foreach (var legend in model.Legends)
        {
            legend.IsLegendVisible = isVisible;
        }
    }

    private void InitializeSharedPlotInteractions()
    {
        foreach (var model in new[] { PressurePlotModel, PowerPlotModel })
        {
            var xAxis = model.Axes.First(axis => axis.Position == AxisPosition.Bottom);
#pragma warning disable CS0618
            xAxis.AxisChanged += OnSharedXAxisChanged;
#pragma warning restore CS0618
            _sharedPlotXAxes.Add(xAxis);
            _plotCursorAnnotations.Add(model, new LineAnnotation
            {
                Type = LineAnnotationType.Vertical,
                Color = OxyColor.Parse("#B8C9D1D9"),
                LineStyle = LineStyle.Dash,
                StrokeThickness = 1.2,
                Layer = AnnotationLayer.BelowSeries
            });
        }
    }

    private void OnSharedXAxisChanged(object? sender, AxisChangedEventArgs e)
    {
        if (_isSynchronizingPlotAxes || sender is not Axis sourceAxis)
        {
            return;
        }

        var minimum = sourceAxis.ActualMinimum;
        var maximum = sourceAxis.ActualMaximum;
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum) || maximum <= minimum)
        {
            return;
        }

        _isSynchronizingPlotAxes = true;
        try
        {
            foreach (var axis in _sharedPlotXAxes)
            {
                if (!ReferenceEquals(axis, sourceAxis))
                {
                    axis.Zoom(minimum, maximum);
                }
            }
        }
        finally
        {
            _isSynchronizingPlotAxes = false;
        }

        InvalidateAllPlots();
    }

    public void UpdateChartHover(double distance)
    {
        if (!double.IsFinite(distance) || _activeSamples.Count == 0)
        {
            ClearChartHover();
            return;
        }

        MeasurementSample? nearest = null;
        var nearestDelta = double.MaxValue;
        for (var i = 0; i < _activeSamples.Count; i++)
        {
            var sample = _activeSamples[i];
            if (!sample.IsInPositionRange)
            {
                continue;
            }

            var delta = Math.Abs(sample.Distance - distance);
            if (nearest is null ||
                delta < nearestDelta ||
                (delta == nearestDelta &&
                 (sample.CycleNumber > nearest.CycleNumber ||
                  (sample.CycleNumber == nearest.CycleNumber && sample.SampleIndex > nearest.SampleIndex))))
            {
                nearest = sample;
                nearestDelta = delta;
            }
        }
        if (nearest is null)
        {
            ClearChartHover();
            return;
        }

        ChartHoverSample = nearest;
        foreach (var pair in _plotCursorAnnotations)
        {
            pair.Value.X = distance;
            if (!pair.Key.Annotations.Contains(pair.Value))
            {
                pair.Key.Annotations.Add(pair.Value);
            }
        }

        InvalidateAllPlots();
    }

    public void ClearChartHover()
    {
        ChartHoverSample = null;
        foreach (var pair in _plotCursorAnnotations)
        {
            pair.Key.Annotations.Remove(pair.Value);
        }

        InvalidateAllPlots();
    }

    private void InvalidateAllPlots()
    {
        PressurePlotModel.InvalidatePlot(true);
        PowerPlotModel.InvalidatePlot(true);
    }

    private void UpdatePlotAxisTitles(AcquisitionSettings settings)
    {
        SetAxesTitle(
            PressurePlotModel,
            "距离 (mm)",
            "压力 (N)",
            $"PLC 地址: {settings.DistanceAddress}",
            $"PLC 地址: {settings.PressureAddress}");
        SetAxesTitle(
            PowerPlotModel,
            "距离 (mm)",
            "功率 (W)",
            $"PLC 地址: {settings.DistanceAddress}",
            $"PLC 地址: {settings.PowerAddress}");
        InvalidateAllPlots();
    }

    private static void SetAxesTitle(
        PlotModel model,
        string xTitle,
        string yTitle,
        string xToolTip,
        string yToolTip)
    {
        if (model.Axes.Count >= 2)
        {
            model.Axes[0].Title = xTitle;
            model.Axes[0].ToolTip = xToolTip;
            model.Axes[1].Title = yTitle;
            model.Axes[1].ToolTip = yToolTip;
        }
    }

    private static PlotModel CreatePlotModel(
        string title,
        string xTitle,
        string yTitle)
    {
        var model = new PlotModel
        {
            Title = title,
            TitleFont = "Microsoft YaHei",
            TitleFontSize = 13,
            TitleColor = OxyColor.Parse("#E6EDF3"),
            DefaultFont = "Microsoft YaHei",
            TextColor = OxyColor.Parse("#E6EDF3"),
            Background = OxyColor.Parse("#0D1117"),
            PlotAreaBackground = OxyColor.Parse("#0D1117"),
            PlotAreaBorderColor = OxyColor.Parse("#30363D"),
            PlotAreaBorderThickness = new OxyThickness(1),
            IsLegendVisible = false
        };

        var xAxis = new LinearAxis
        {
            Position = AxisPosition.Bottom,
            Title = xTitle,
            TitleFontSize = 11,
            MajorGridlineStyle = LineStyle.Dash,
            MajorGridlineColor = OxyColor.Parse("#30363D"),
            MinorGridlineStyle = LineStyle.Dot,
            MinorGridlineColor = OxyColor.Parse("#21262D"),
            AxislineColor = OxyColor.Parse("#30363D"),
            TicklineColor = OxyColor.Parse("#8B949E"),
            TextColor = OxyColor.Parse("#8B949E"),
            TitleColor = OxyColor.Parse("#E6EDF3")
        };

        var yAxis = new LinearAxis
        {
            Position = AxisPosition.Left,
            Title = yTitle,
            TitleFontSize = 11,
            MajorGridlineStyle = LineStyle.Dash,
            MajorGridlineColor = OxyColor.Parse("#30363D"),
            MinorGridlineStyle = LineStyle.Dot,
            MinorGridlineColor = OxyColor.Parse("#21262D"),
            AxislineColor = OxyColor.Parse("#30363D"),
            TicklineColor = OxyColor.Parse("#8B949E"),
            TextColor = OxyColor.Parse("#8B949E"),
            TitleColor = OxyColor.Parse("#E6EDF3")
        };

        model.Axes.Add(xAxis);
        model.Axes.Add(yAxis);
        model.Legends.Add(new Legend
        {
            IsLegendVisible = false,
            LegendPlacement = LegendPlacement.Inside,
            LegendPosition = LegendPosition.RightTop,
            LegendOrientation = LegendOrientation.Vertical,
            LegendBackground = OxyColor.Parse("#D8161B22"),
            LegendBorder = OxyColor.Parse("#30363D"),
            LegendTextColor = OxyColor.Parse("#E6EDF3"),
            LegendBorderThickness = 1,
            LegendFontSize = 10
        });
        return model;
    }

    private void SubscribeToSettingsEditorChanges()
    {
        foreach (var channel in GetSettingsAddressChannels())
        {
            channel.PropertyChanged += OnSettingsAddressChannelPropertyChanged;
        }
    }

    private void OnSettingsAddressChannelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AddressChannelViewModel.AddressText)
            or nameof(AddressChannelViewModel.DataType)
            or nameof(AddressChannelViewModel.IsValid))
        {
            RefreshSettingsEditorState();
        }
    }

    private void RefreshSettingsEditorState(bool preserveFeedback = false)
    {
        var draft = BuildSettingsSnapshot();
        var validationErrors = GetSettingsValidationErrorInfos();

        SettingsValidationErrorCount = validationErrors.Count;
        CommunicationErrorCount = validationErrors.Count(e => e.Section == SettingsErrorSection.Communication);
        PlcAddressErrorCount = validationErrors.Count(e => e.Section == SettingsErrorSection.PlcAddress);
        ScaleAndReportErrorCount = validationErrors.Count(e => e.Section == SettingsErrorSection.ScaleAndReport);
        ReportInfoErrorCount = validationErrors.Count(e => e.Section == SettingsErrorSection.ReportInfo);
        IsSettingsDirty = _savedSettings is not null && !AreSettingsEquivalent(draft, _savedSettings);
        UpdateSettingsChangeSummary(draft);
        if (SettingsValidationErrorCount > 0 || IsSettingsDirty)
        {
            SettingsSaveSucceeded = false;
            if (!IsRunningSettingsProbe)
            {
                if (SettingsProbeHasResult)
                {
                    SettingsProbeMessage = "设置已修改，之前的测试结果已失效，请重新测试。";
                }

                SettingsProbeHasResult = false;
                SettingsProbeSucceeded = false;
            }

            if (!IsRunningScaleProbe)
            {
                if (ScaleProbeHasResult)
                {
                    ScaleProbeMessage = "设置已修改，之前的电子秤测试结果已失效，请重新测试。";
                }

                ScaleProbeHasResult = false;
                ScaleProbeSucceeded = false;
            }
        }

        if (!IsRunningSettingsProbe && !SettingsProbeHasResult)
        {
            ClearAllChannelProbeResults();
        }

        OnPropertyChanged(nameof(IpAddressValidationMessage));
        OnPropertyChanged(nameof(PortValidationMessage));
        OnPropertyChanged(nameof(SlaveIdValidationMessage));
        OnPropertyChanged(nameof(BrushWidthValidationMessage));
        OnPropertyChanged(nameof(CreviceLengthValidationMessage));
        OnPropertyChanged(nameof(ScaleBaudRateValidationMessage));
        OnPropertyChanged(nameof(ScaleCaptureValidationMessage));
        OnPropertyChanged(nameof(ReportOutputValidationMessage));
        OnPropertyChanged(nameof(ReportTemplateValidationMessage));
        OnPropertyChanged(nameof(ReportCompanyNameChineseValidationMessage));
        OnPropertyChanged(nameof(ReportCompanyNameEnglishValidationMessage));
        OnPropertyChanged(nameof(ReportProductNumberValidationMessage));
        OnPropertyChanged(nameof(ReportProductNameValidationMessage));
        OnPropertyChanged(nameof(ReportOperatorValidationMessage));
        OnPropertyChanged(nameof(ReportTestNumberChineseValidationMessage));
        OnPropertyChanged(nameof(ReportTestNumberEnglishValidationMessage));
        OnPropertyChanged(nameof(ReportDepartmentChineseValidationMessage));
        OnPropertyChanged(nameof(ReportDepartmentEnglishValidationMessage));
        OnPropertyChanged(nameof(HasIpAddressValidationError));
        OnPropertyChanged(nameof(HasPortValidationError));
        OnPropertyChanged(nameof(HasSlaveIdValidationError));
        OnPropertyChanged(nameof(HasBrushWidthValidationError));
        OnPropertyChanged(nameof(HasCreviceLengthValidationError));
        OnPropertyChanged(nameof(HasScaleBaudRateValidationError));
        OnPropertyChanged(nameof(HasScaleCaptureValidationError));
        OnPropertyChanged(nameof(HasReportOutputValidationError));
        OnPropertyChanged(nameof(HasReportTemplateValidationError));
        OnPropertyChanged(nameof(HasReportCompanyNameChineseValidationError));
        OnPropertyChanged(nameof(HasReportCompanyNameEnglishValidationError));
        OnPropertyChanged(nameof(HasReportProductNumberValidationError));
        OnPropertyChanged(nameof(HasReportProductNameValidationError));
        OnPropertyChanged(nameof(HasReportOperatorValidationError));
        OnPropertyChanged(nameof(HasReportTestNumberChineseValidationError));
        OnPropertyChanged(nameof(HasReportTestNumberEnglishValidationError));
        OnPropertyChanged(nameof(HasReportDepartmentChineseValidationError));
        OnPropertyChanged(nameof(HasReportDepartmentEnglishValidationError));

        if (!preserveFeedback && !IsSavingSettings)
        {
            SettingsFeedbackMessage = SettingsValidationErrorCount > 0
                ? $"还有 {SettingsValidationErrorCount} 项配置需要修正，请处理后再保存。"
                : IsSettingsDirty
                    ? "设置已修改；建议先测试，再点击“保存并应用”。"
                    : SettingsSaveSucceeded
                        ? "设置已保存并应用，当前内容与已保存配置一致。"
                        : "当前配置有效，与已保存内容一致。";
        }

        SaveAndApplyConfigCommand.NotifyCanExecuteChanged();
        SaveAndApplyAndCloseCommand.NotifyCanExecuteChanged();
        DiscardSettingsChangesCommand.NotifyCanExecuteChanged();
        TestSettingsConnectionCommand.NotifyCanExecuteChanged();
        TestSettingsReadOnceCommand.NotifyCanExecuteChanged();
        TestChannelReadCommand.NotifyCanExecuteChanged();
        TestScaleConnectionCommand.NotifyCanExecuteChanged();
        RestoreDefaultAddressesCommand.NotifyCanExecuteChanged();
        ExportSettingsProfileCommand.NotifyCanExecuteChanged();
        ImportSettingsProfileCommand.NotifyCanExecuteChanged();
    }

    private void UpdateSettingsChangeSummary(AcquisitionSettings draft)
    {
        if (_savedSettings is null)
        {
            SettingsChangeSummary = string.Empty;
            SettingsChangeSummaryFull = string.Empty;
            return;
        }

        var saved = _savedSettings;
        var changes = new List<string>();
        AddText("PLC IP 地址", saved.IpAddress, draft.IpAddress);
        AddText("PLC 端口", saved.Port.ToString(), draft.Port.ToString());
        AddText("从站号", saved.SlaveId.ToString(), draft.SlaveId.ToString());
        AddText("PLC 系列", saved.PlcSeries.ToString(), draft.PlcSeries.ToString());
        AddText("字节序", saved.ByteOrder.ToString(), draft.ByteOrder.ToString());
        AddChannel("允许采集触发", saved.TriggerAddress, saved.TriggerDataType, draft.TriggerAddress, draft.TriggerDataType);
        AddChannel("吸灰次数", saved.CycleCountAddress, saved.CycleCountDataType, draft.CycleCountAddress, draft.CycleCountDataType);
        AddChannel("吸灰器距离", saved.DistanceAddress, saved.DistanceDataType, draft.DistanceAddress, draft.DistanceDataType);
        AddChannel("压力", saved.PressureAddress, saved.PressureDataType, draft.PressureAddress, draft.PressureDataType);
        AddChannel("电压", saved.VoltageAddress, saved.VoltageDataType, draft.VoltageAddress, draft.VoltageDataType);
        AddChannel("电流", saved.CurrentAddress, saved.CurrentDataType, draft.CurrentAddress, draft.CurrentDataType);
        AddChannel("功率", saved.PowerAddress, saved.PowerDataType, draft.PowerAddress, draft.PowerDataType);
        AddChannel("过滤起始位置", saved.StartPositionAddress, saved.StartPositionDataType, draft.StartPositionAddress, draft.StartPositionDataType);
        AddChannel("过滤结束位置", saved.EndPositionAddress, saved.EndPositionDataType, draft.EndPositionAddress, draft.EndPositionDataType);
        AddChannel("施力方向", saved.ForceDirectionAddress, saved.ForceDirectionDataType, draft.ForceDirectionAddress, draft.ForceDirectionDataType);
        AddChannel("撒灰起点", saved.AshSpreadStartAddress, saved.AshSpreadStartDataType, draft.AshSpreadStartAddress, draft.AshSpreadStartDataType);
        AddChannel("撒灰终点", saved.AshSpreadEndAddress, saved.AshSpreadEndDataType, draft.AshSpreadEndAddress, draft.AshSpreadEndDataType);
        AddChannel("撒灰次数", saved.AshSpreadCountAddress, saved.AshSpreadCountDataType, draft.AshSpreadCountAddress, draft.AshSpreadCountDataType);
        AddChannel("压灰起点", saved.AshPressStartAddress, saved.AshPressStartDataType, draft.AshPressStartAddress, draft.AshPressStartDataType);
        AddChannel("压灰终点", saved.AshPressEndAddress, saved.AshPressEndDataType, draft.AshPressEndAddress, draft.AshPressEndDataType);
        AddChannel("压灰次数", saved.AshPressCountAddress, saved.AshPressCountDataType, draft.AshPressCountAddress, draft.AshPressCountDataType);
        AddText("吸灰小数位", saved.PositionDecimalPlaces.ToString(), draft.PositionDecimalPlaces.ToString());
        AddText("撒灰小数位", saved.AshSpreadDecimalPlaces.ToString(), draft.AshSpreadDecimalPlaces.ToString());
        AddText("压灰小数位", saved.AshPressDecimalPlaces.ToString(), draft.AshPressDecimalPlaces.ToString());
        AddText("测试模式", saved.TestMode.ToString(), draft.TestMode.ToString());
        AddText("地刷宽度 (mm)", saved.BrushWidthMillimeters.ToString("0.##"), draft.BrushWidthMillimeters.ToString("0.##"));
        AddText("地板缝长度 (m)", saved.CreviceLengthMeters.ToString("0.##"), draft.CreviceLengthMeters.ToString("0.##"));
        AddText("电子秤串口", DisplayScalePort(saved.ScalePortName), DisplayScalePort(draft.ScalePortName));
        AddText("电子秤波特率", saved.ScaleBaudRate.ToString(), draft.ScaleBaudRate.ToString());
        AddText("单次读取超时 (ms)", saved.ScaleCaptureMilliseconds.ToString(), draft.ScaleCaptureMilliseconds.ToString());
        AddText("报表输出目录", saved.ReportOutputDirectory, draft.ReportOutputDirectory);
        AddText("报表模板", saved.ReportTemplateFileName, draft.ReportTemplateFileName);
        AddText("导出后自动打开 Excel", saved.OpenReportAfterExport ? "开" : "关", draft.OpenReportAfterExport ? "开" : "关");
        AddText("中文公司名称", saved.ReportCompanyNameChinese, draft.ReportCompanyNameChinese);
        AddText("英文公司名称", saved.ReportCompanyNameEnglish, draft.ReportCompanyNameEnglish);
        AddText("产品编号", saved.ReportProductNumber, draft.ReportProductNumber);
        AddText("产品名称", saved.ReportProductName, draft.ReportProductName);
        AddText("作业员（测试员）", saved.ReportOperator, draft.ReportOperator);
        AddText("中文测试编号", saved.ReportTestNumberChinese, draft.ReportTestNumberChinese);
        AddText("英文测试编号", saved.ReportTestNumberEnglish, draft.ReportTestNumberEnglish);
        AddText("中文测试部门", saved.ReportDepartmentChinese, draft.ReportDepartmentChinese);
        AddText("英文测试部门", saved.ReportDepartmentEnglish, draft.ReportDepartmentEnglish);
        AddText("内置模拟 PLC", saved.UseSimulator ? "启用" : "停用", draft.UseSimulator ? "启用" : "停用");

        SettingsChangeSummaryFull = string.Join("；", changes);
        SettingsChangeSummary = changes.Count == 0
            ? string.Empty
            : changes.Count <= 3
                ? $"待保存修改：{string.Join("；", changes)}"
                : $"待保存修改：{string.Join("；", changes.Take(3))}；等共 {changes.Count} 项";

        void AddText(string label, string oldValue, string newValue)
        {
            if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
            {
                changes.Add($"{label} {oldValue} → {newValue}");
            }
        }

        void AddChannel(string label, string oldAddress, PlcDataType oldType, string newAddress, PlcDataType newType)
        {
            if (!string.Equals(oldAddress, newAddress, StringComparison.Ordinal))
            {
                changes.Add($"{label}地址 {DisplayEmpty(oldAddress)} → {DisplayEmpty(newAddress)}");
            }

            if (oldType != newType)
            {
                changes.Add($"{label}类型 {oldType} → {newType}");
            }
        }

        static string DisplayScalePort(string value) => string.IsNullOrWhiteSpace(value) ? "自动选择" : value;
        static string DisplayEmpty(string value) => string.IsNullOrWhiteSpace(value) ? "未配置" : value;
    }

    public SettingsValidationErrorInfo? GetFirstSettingsError() =>
        GetSettingsValidationErrorInfos().FirstOrDefault();

    public IReadOnlyList<SettingsValidationErrorInfo> GetSettingsErrors() =>
        GetSettingsValidationErrorInfos();

    private List<SettingsValidationErrorInfo> GetSettingsValidationErrorInfos()
    {
        var errors = new List<SettingsValidationErrorInfo>();
        if (HasIpAddressValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                IpAddressValidationMessage,
                SettingsErrorSection.Communication,
                nameof(IpAddress)));
        }
        if (HasPortValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                PortValidationMessage,
                SettingsErrorSection.Communication,
                nameof(Port)));
        }
        if (HasSlaveIdValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                SlaveIdValidationMessage,
                SettingsErrorSection.Communication,
                nameof(SlaveId)));
        }

        foreach (var channel in GetSettingsAddressChannels())
        {
            if (!channel.IsValid)
            {
                // TargetKey 使用稳定的通道键（与试读、回填使用同一套键），UI 侧按字典直接定位目标控件。
                errors.Add(new SettingsValidationErrorInfo(
                    $"{channel.Label}: {channel.ValidationError}",
                    SettingsErrorSection.PlcAddress,
                    ResolveChannelKey(channel) ?? channel.Label,
                    channel));
            }
        }

        if (HasScaleBaudRateValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ScaleBaudRateValidationMessage,
                SettingsErrorSection.ScaleAndReport,
                nameof(ScaleBaudRate)));
        }
        if (HasScaleCaptureValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ScaleCaptureValidationMessage,
                SettingsErrorSection.ScaleAndReport,
                nameof(ScaleCaptureMilliseconds)));
        }
        if (HasBrushWidthValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                BrushWidthValidationMessage,
                SettingsErrorSection.ScaleAndReport,
                nameof(BrushWidthMillimeters)));
        }
        if (HasCreviceLengthValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                CreviceLengthValidationMessage,
                SettingsErrorSection.ScaleAndReport,
                nameof(CreviceLengthMeters)));
        }
        if (HasReportOutputValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportOutputValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportOutputDirectory)));
        }
        if (HasReportTemplateValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportTemplateValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportTemplateFileName)));
        }
        if (HasReportCompanyNameChineseValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportCompanyNameChineseValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportCompanyNameChinese)));
        }
        if (HasReportCompanyNameEnglishValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportCompanyNameEnglishValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportCompanyNameEnglish)));
        }
        if (HasReportProductNumberValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportProductNumberValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportProductNumber)));
        }
        if (HasReportProductNameValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportProductNameValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportProductName)));
        }
        if (HasReportOperatorValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportOperatorValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportOperator)));
        }
        if (HasReportTestNumberChineseValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportTestNumberChineseValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportTestNumberChinese)));
        }
        if (HasReportTestNumberEnglishValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportTestNumberEnglishValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportTestNumberEnglish)));
        }
        if (HasReportDepartmentChineseValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportDepartmentChineseValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportDepartmentChinese)));
        }
        if (HasReportDepartmentEnglishValidationError)
        {
            errors.Add(new SettingsValidationErrorInfo(
                ReportDepartmentEnglishValidationMessage,
                SettingsErrorSection.ReportInfo,
                nameof(ReportDepartmentEnglish)));
        }

        return errors;
    }

    private AddressChannelViewModel[] GetSettingsAddressChannels() =>
    [
        TriggerChannel,
        CycleCountChannel,
        DistanceChannel,
        PressureChannel,
        VoltageChannel,
        CurrentChannel,
        PowerChannel,
        StartPositionChannel,
        EndPositionChannel,
        ForceDirectionChannel,
        AshSpreadStartChannel,
        AshSpreadEndChannel,
        AshSpreadCountChannel,
        AshPressStartChannel,
        AshPressEndChannel,
        AshPressCountChannel
    ];

    private AcquisitionSettings BuildSettingsSnapshot() => new()
    {
        ProfileVersion = AcquisitionLimits.CurrentProfileVersion,
        IpAddress = IpAddress.Trim(),
        Port = Port,
        SlaveId = SlaveId,
        PlcSeries = SelectedPlcSeries,
        ByteOrder = SelectedByteOrder,
        TriggerAddress = TriggerChannel.AddressText.Trim(),
        TriggerDataType = TriggerChannel.DataType,
        CycleCountAddress = CycleCountChannel.AddressText.Trim(),
        CycleCountDataType = CycleCountChannel.DataType,
        DistanceAddress = DistanceChannel.AddressText.Trim(),
        DistanceDataType = DistanceChannel.DataType,
        PressureAddress = PressureChannel.AddressText.Trim(),
        PressureDataType = PressureChannel.DataType,
        VoltageAddress = VoltageChannel.AddressText.Trim(),
        VoltageDataType = VoltageChannel.DataType,
        CurrentAddress = CurrentChannel.AddressText.Trim(),
        CurrentDataType = CurrentChannel.DataType,
        PowerAddress = PowerChannel.AddressText.Trim(),
        PowerDataType = PowerChannel.DataType,
        StartPositionAddress = StartPositionChannel.AddressText.Trim(),
        StartPositionDataType = StartPositionChannel.DataType,
        EndPositionAddress = EndPositionChannel.AddressText.Trim(),
        EndPositionDataType = EndPositionChannel.DataType,
        ForceDirectionAddress = ForceDirectionChannel.AddressText.Trim(),
        ForceDirectionDataType = ForceDirectionChannel.DataType,
        AshSpreadStartAddress = AshSpreadStartChannel.AddressText.Trim(),
        AshSpreadStartDataType = AshSpreadStartChannel.DataType,
        AshSpreadEndAddress = AshSpreadEndChannel.AddressText.Trim(),
        AshSpreadEndDataType = AshSpreadEndChannel.DataType,
        AshSpreadCountAddress = AshSpreadCountChannel.AddressText.Trim(),
        AshSpreadCountDataType = AshSpreadCountChannel.DataType,
        AshPressStartAddress = AshPressStartChannel.AddressText.Trim(),
        AshPressStartDataType = AshPressStartChannel.DataType,
        AshPressEndAddress = AshPressEndChannel.AddressText.Trim(),
        AshPressEndDataType = AshPressEndChannel.DataType,
        AshPressCountAddress = AshPressCountChannel.AddressText.Trim(),
        AshPressCountDataType = AshPressCountChannel.DataType,
        AshSpreadDecimalPlaces = PositionValueFormat.ClampDecimalPlaces(AshSpreadDecimalPlaces),
        AshPressDecimalPlaces = PositionValueFormat.ClampDecimalPlaces(AshPressDecimalPlaces),
        PositionDecimalPlaces = PositionValueFormat.ClampDecimalPlaces(PositionDecimalPlaces),
        PositionSpikeThresholdMm = _positionSpikeThresholdMm,
        TestMode = TestMode,
        BrushWidthMillimeters = BrushWidthMillimeters,
        CreviceLengthMeters = CreviceLengthMeters,
        ScalePortName = ScalePortName.Trim(),
        ScaleBaudRate = ScaleBaudRate,
        ScaleCaptureMilliseconds = ScaleCaptureMilliseconds,
        ReportOutputDirectory = ReportOutputDirectory.Trim(),
        ReportTemplateFileName = ReportTemplateFileName.Trim(),
        OpenReportAfterExport = OpenReportAfterExport,
        ReportCompanyNameChinese = ReportCompanyNameChinese.Trim(),
        ReportCompanyNameEnglish = ReportCompanyNameEnglish.Trim(),
        ReportProductNumber = ReportProductNumber.Trim(),
        ReportProductName = ReportProductName.Trim(),
        ReportOperator = ReportOperator.Trim(),
        ReportTestNumberChinese = ReportTestNumberChinese.Trim(),
        ReportTestNumberEnglish = ReportTestNumberEnglish.Trim(),
        ReportDepartmentChinese = ReportDepartmentChinese.Trim(),
        ReportDepartmentEnglish = ReportDepartmentEnglish.Trim(),
        UseSimulator = UseSimulator
    };

    private bool TryBuildSettings(out AcquisitionSettings settings, out string? error)
    {
        settings = BuildSettingsSnapshot();
        try
        {
            DataAcquisitionService.ValidateSettings(settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private bool TryBuildConnectionSettings(out AcquisitionSettings settings, out string? error)
    {
        if (_isSettingsDialogOpen && _savedSettings is not null)
        {
            settings = _savedSettings.Clone();
            try
            {
                DataAcquisitionService.ValidateSettings(settings);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        return TryBuildSettings(out settings, out error);
    }

    private static bool AreSettingsEquivalent(AcquisitionSettings left, AcquisitionSettings right) =>
        string.Equals(left.IpAddress, right.IpAddress, StringComparison.Ordinal) &&
        left.Port == right.Port &&
        left.SlaveId == right.SlaveId &&
        left.PlcSeries == right.PlcSeries &&
        left.ByteOrder == right.ByteOrder &&
        string.Equals(left.TriggerAddress, right.TriggerAddress, StringComparison.Ordinal) &&
        left.TriggerDataType == right.TriggerDataType &&
        string.Equals(left.CycleCountAddress, right.CycleCountAddress, StringComparison.Ordinal) &&
        left.CycleCountDataType == right.CycleCountDataType &&
        string.Equals(left.DistanceAddress, right.DistanceAddress, StringComparison.Ordinal) &&
        left.DistanceDataType == right.DistanceDataType &&
        string.Equals(left.PressureAddress, right.PressureAddress, StringComparison.Ordinal) &&
        left.PressureDataType == right.PressureDataType &&
        string.Equals(left.VoltageAddress, right.VoltageAddress, StringComparison.Ordinal) &&
        left.VoltageDataType == right.VoltageDataType &&
        string.Equals(left.CurrentAddress, right.CurrentAddress, StringComparison.Ordinal) &&
        left.CurrentDataType == right.CurrentDataType &&
        string.Equals(left.PowerAddress, right.PowerAddress, StringComparison.Ordinal) &&
        left.PowerDataType == right.PowerDataType &&
        string.Equals(left.StartPositionAddress, right.StartPositionAddress, StringComparison.Ordinal) &&
        left.StartPositionDataType == right.StartPositionDataType &&
        string.Equals(left.EndPositionAddress, right.EndPositionAddress, StringComparison.Ordinal) &&
        left.EndPositionDataType == right.EndPositionDataType &&
        string.Equals(left.ForceDirectionAddress, right.ForceDirectionAddress, StringComparison.Ordinal) &&
        left.ForceDirectionDataType == right.ForceDirectionDataType &&
        string.Equals(left.AshSpreadStartAddress, right.AshSpreadStartAddress, StringComparison.Ordinal) &&
        left.AshSpreadStartDataType == right.AshSpreadStartDataType &&
        string.Equals(left.AshSpreadEndAddress, right.AshSpreadEndAddress, StringComparison.Ordinal) &&
        left.AshSpreadEndDataType == right.AshSpreadEndDataType &&
        string.Equals(left.AshSpreadCountAddress, right.AshSpreadCountAddress, StringComparison.Ordinal) &&
        left.AshSpreadCountDataType == right.AshSpreadCountDataType &&
        string.Equals(left.AshPressStartAddress, right.AshPressStartAddress, StringComparison.Ordinal) &&
        left.AshPressStartDataType == right.AshPressStartDataType &&
        string.Equals(left.AshPressEndAddress, right.AshPressEndAddress, StringComparison.Ordinal) &&
        left.AshPressEndDataType == right.AshPressEndDataType &&
        string.Equals(left.AshPressCountAddress, right.AshPressCountAddress, StringComparison.Ordinal) &&
        left.AshPressCountDataType == right.AshPressCountDataType &&
        left.AshSpreadDecimalPlaces == right.AshSpreadDecimalPlaces &&
        left.AshPressDecimalPlaces == right.AshPressDecimalPlaces &&
        left.PositionDecimalPlaces == right.PositionDecimalPlaces &&
        Math.Abs(left.PositionSpikeThresholdMm - right.PositionSpikeThresholdMm) < 0.0001 &&
        left.TestMode == right.TestMode &&
        Math.Abs(left.BrushWidthMillimeters - right.BrushWidthMillimeters) < 0.001f &&
        Math.Abs(left.CreviceLengthMeters - right.CreviceLengthMeters) < 0.0001f &&
        string.Equals(left.ScalePortName, right.ScalePortName, StringComparison.Ordinal) &&
        left.ScaleBaudRate == right.ScaleBaudRate &&
        left.ScaleCaptureMilliseconds == right.ScaleCaptureMilliseconds &&
        string.Equals(left.ReportOutputDirectory, right.ReportOutputDirectory, StringComparison.Ordinal) &&
        string.Equals(left.ReportTemplateFileName, right.ReportTemplateFileName, StringComparison.Ordinal) &&
        left.OpenReportAfterExport == right.OpenReportAfterExport &&
        string.Equals(left.ReportCompanyNameChinese, right.ReportCompanyNameChinese, StringComparison.Ordinal) &&
        string.Equals(left.ReportCompanyNameEnglish, right.ReportCompanyNameEnglish, StringComparison.Ordinal) &&
        string.Equals(left.ReportProductNumber, right.ReportProductNumber, StringComparison.Ordinal) &&
        string.Equals(left.ReportProductName, right.ReportProductName, StringComparison.Ordinal) &&
        string.Equals(left.ReportOperator, right.ReportOperator, StringComparison.Ordinal) &&
        string.Equals(left.ReportTestNumberChinese, right.ReportTestNumberChinese, StringComparison.Ordinal) &&
        string.Equals(left.ReportTestNumberEnglish, right.ReportTestNumberEnglish, StringComparison.Ordinal) &&
        string.Equals(left.ReportDepartmentChinese, right.ReportDepartmentChinese, StringComparison.Ordinal) &&
        string.Equals(left.ReportDepartmentEnglish, right.ReportDepartmentEnglish, StringComparison.Ordinal) &&
        left.UseSimulator == right.UseSimulator;

    private void ApplySettingsToViewModel(AcquisitionSettings s)
    {
        _suppressSimulatorAutoSwitch = true;
        try
        {
            IpAddress = s.IpAddress;
            Port = s.Port;
            SlaveId = s.SlaveId;
            SelectedPlcSeries = s.PlcSeries;
            SelectedByteOrder = s.ByteOrder;
            TestMode = s.TestMode;
            BrushWidthMillimeters = s.BrushWidthMillimeters;
            CreviceLengthMeters = s.CreviceLengthMeters;
            ScalePortName = s.ScalePortName;
            ScaleBaudRate = s.ScaleBaudRate;
            EnsureScaleBaudRateOption(s.ScaleBaudRate);
            ScaleCaptureMilliseconds = s.ScaleCaptureMilliseconds;
            ReportOutputDirectory = s.ReportOutputDirectory;
            ReportTemplateFileName = s.ReportTemplateFileName;
            OpenReportAfterExport = s.OpenReportAfterExport;
            ReportCompanyNameChinese = s.ReportCompanyNameChinese;
            ReportCompanyNameEnglish = s.ReportCompanyNameEnglish;
            ReportProductNumber = s.ReportProductNumber;
            ReportProductName = s.ReportProductName;
            ReportOperator = s.ReportOperator;
            ReportTestNumberChinese = s.ReportTestNumberChinese;
            ReportTestNumberEnglish = s.ReportTestNumberEnglish;
            ReportDepartmentChinese = s.ReportDepartmentChinese;
            ReportDepartmentEnglish = s.ReportDepartmentEnglish;
            UseSimulator = s.UseSimulator;
            PositionDecimalPlaces = PositionValueFormat.ClampDecimalPlaces(s.PositionDecimalPlaces);
            _positionSpikeThresholdMm = s.PositionSpikeThresholdMm;
            AshSpreadDecimalPlaces = PositionValueFormat.ClampDecimalPlaces(s.AshSpreadDecimalPlaces);
            AshPressDecimalPlaces = PositionValueFormat.ClampDecimalPlaces(s.AshPressDecimalPlaces);
        }
        finally
        {
            _suppressSimulatorAutoSwitch = false;
        }

        ApplyAddressChannelsToViewModel(s);
        RefreshSettingsEditorState();
    }

    private void ApplyAddressChannelsToViewModel(AcquisitionSettings s)
    {
        TriggerChannel.SetPlcSeries(s.PlcSeries);
        TriggerChannel.AddressText = s.TriggerAddress;
        TriggerChannel.DataType = s.TriggerDataType;

        CycleCountChannel.SetPlcSeries(s.PlcSeries);
        CycleCountChannel.AddressText = s.CycleCountAddress;
        CycleCountChannel.DataType = s.CycleCountDataType;

        DistanceChannel.SetPlcSeries(s.PlcSeries);
        DistanceChannel.AddressText = s.DistanceAddress;
        DistanceChannel.DataType = s.DistanceDataType;

        PressureChannel.SetPlcSeries(s.PlcSeries);
        PressureChannel.AddressText = s.PressureAddress;
        PressureChannel.DataType = s.PressureDataType;

        VoltageChannel.SetPlcSeries(s.PlcSeries);
        VoltageChannel.AddressText = s.VoltageAddress;
        VoltageChannel.DataType = s.VoltageDataType;

        CurrentChannel.SetPlcSeries(s.PlcSeries);
        CurrentChannel.AddressText = s.CurrentAddress;
        CurrentChannel.DataType = s.CurrentDataType;

        PowerChannel.SetPlcSeries(s.PlcSeries);
        PowerChannel.AddressText = s.PowerAddress;
        PowerChannel.DataType = s.PowerDataType;

        StartPositionChannel.SetPlcSeries(s.PlcSeries);
        StartPositionChannel.AddressText = s.StartPositionAddress;
        StartPositionChannel.DataType = s.StartPositionDataType;

        EndPositionChannel.SetPlcSeries(s.PlcSeries);
        EndPositionChannel.AddressText = s.EndPositionAddress;
        EndPositionChannel.DataType = s.EndPositionDataType;

        ForceDirectionChannel.SetPlcSeries(s.PlcSeries);
        ForceDirectionChannel.AddressText = s.ForceDirectionAddress;
        ForceDirectionChannel.DataType = s.ForceDirectionDataType;

        AshSpreadStartChannel.SetPlcSeries(s.PlcSeries);
        AshSpreadStartChannel.AddressText = s.AshSpreadStartAddress;
        AshSpreadStartChannel.DataType = s.AshSpreadStartDataType;

        AshSpreadEndChannel.SetPlcSeries(s.PlcSeries);
        AshSpreadEndChannel.AddressText = s.AshSpreadEndAddress;
        AshSpreadEndChannel.DataType = s.AshSpreadEndDataType;

        AshSpreadCountChannel.SetPlcSeries(s.PlcSeries);
        AshSpreadCountChannel.AddressText = s.AshSpreadCountAddress;
        AshSpreadCountChannel.DataType = s.AshSpreadCountDataType;

        AshPressStartChannel.SetPlcSeries(s.PlcSeries);
        AshPressStartChannel.AddressText = s.AshPressStartAddress;
        AshPressStartChannel.DataType = s.AshPressStartDataType;

        AshPressEndChannel.SetPlcSeries(s.PlcSeries);
        AshPressEndChannel.AddressText = s.AshPressEndAddress;
        AshPressEndChannel.DataType = s.AshPressEndDataType;

        AshPressCountChannel.SetPlcSeries(s.PlcSeries);
        AshPressCountChannel.AddressText = s.AshPressCountAddress;
        AshPressCountChannel.DataType = s.AshPressCountDataType;

        var places = PositionValueFormat.ClampDecimalPlaces(s.PositionDecimalPlaces);
        DistanceChannel.SetPositionDecimalPlaces(places);
        StartPositionChannel.SetPositionDecimalPlaces(places);
        EndPositionChannel.SetPositionDecimalPlaces(places);
        var ashSpreadPlaces = PositionValueFormat.ClampDecimalPlaces(s.AshSpreadDecimalPlaces);
        AshSpreadStartChannel.SetPositionDecimalPlaces(ashSpreadPlaces);
        AshSpreadEndChannel.SetPositionDecimalPlaces(ashSpreadPlaces);
        var ashPressPlaces = PositionValueFormat.ClampDecimalPlaces(s.AshPressDecimalPlaces);
        AshPressStartChannel.SetPositionDecimalPlaces(ashPressPlaces);
        AshPressEndChannel.SetPositionDecimalPlaces(ashPressPlaces);
    }

    private void SetStatusMessage(string message, UiMessageSeverity severity)
    {
        StatusSeverity = severity;
        StatusMessage = message;
    }

    private void AppendLog(string message, UiMessageSeverity severity = UiMessageSeverity.Info)
    {
        try
        {
            var line = $"[{severity}] {message}";
            if (severity == UiMessageSeverity.Error)
            {
                AppFileLog.Error("APP", line);
            }
            else if (severity == UiMessageSeverity.Warning)
            {
                AppFileLog.Warning("APP", line);
            }
            else
            {
                AppFileLog.Info("APP", line);
            }
        }
        catch
        {
            // 文件日志失败不影响界面日志。
        }

        // 采集线程、串口线程与后台持久化回调都可能调用这里；ActivityLogs / VisibleActivityLogs
        // 绑定到界面列表，只能在调度程序线程上修改，否则会抛跨线程 NotSupportedException。
        // 在 UI 线程调用时 _dispatcher.Invoke 同步内联执行；在后台线程调用时投递到 UI 线程。
        _dispatcher.Invoke(() => AppendLogOnUiThread(message, severity));
    }

    private void AppendLogOnUiThread(string message, UiMessageSeverity severity)
    {
        lock (_activityLogSync)
        {
            ActivityLogs.Insert(0, new ActivityLogEntry(DateTime.Now, severity, message));
            if (ActivityLogs.Count > 100)
            {
                ActivityLogs.RemoveAt(ActivityLogs.Count - 1);
            }

            RebuildVisibleActivityLogs();
        }
    }

    private void RebuildVisibleActivityLogs()
    {
        // 先快照再遍历：ActivityLogs 可能同时被采集线程或后台持久化回调修改（AppendLog），
        // 直接枚举 ObservableCollection 会抛出“Collection was modified”。
        lock (_activityLogSync)
        {
            var snapshot = ActivityLogs.ToArray();
            var filter = SelectedActivityLogFilter;
            VisibleActivityLogs.Clear();
            foreach (var entry in snapshot)
            {
                var matched = filter switch
                {
                    "信息" => entry.Severity == UiMessageSeverity.Info,
                    "警告" => entry.Severity == UiMessageSeverity.Warning,
                    "错误" => entry.Severity == UiMessageSeverity.Error,
                    _ => true
                };
                if (matched)
                {
                    VisibleActivityLogs.Add(entry);
                }
            }

            OnPropertyChanged(nameof(ActivityLogResultCountText));
        }
    }

    private void QueuePersistence(Func<Task> operation)
    {
        lock (_persistenceSync)
        {
            var previous = _persistenceTail;
            // 始终切到线程池串行执行持久化：避免首个 await 之前的同步段（如 SQLite 建会话/批量写库）
            // 在 20 ms 采集轮询线程上内联执行，把轮询/本轮采样时间窗拖慢几百毫秒。
            _persistenceTail = Task.Run(() => RunPersistenceOperationAsync(previous, operation));
        }
    }

    private async Task RunPersistenceOperationAsync(Task previous, Func<Task> operation)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
                AppendLog($"前一项数据保存异常: {ex.Message}", UiMessageSeverity.Error));
        }

        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
                AppendLog($"数据持久化队列异常: {ex.Message}", UiMessageSeverity.Error));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _isDisposed = true;
        _rawSampleRecorder.Dispose();
        await StopAutoConnectionSupervisorAsync().ConfigureAwait(false);
        await _acquisitionService.DisposeAsync().ConfigureAwait(false);
        if (_scaleReader is not null)
        {
            _scaleReader.WeightReceived -= OnScaleWeightReceived;
            _scaleReader.ErrorOccurred -= OnScaleErrorOccurred;
            await _scaleReader.DisposeAsync().ConfigureAwait(false);
        }
        Task persistence;
        lock (_persistenceSync)
        {
            persistence = _persistenceTail;
        }
        await persistence.ConfigureAwait(false);
        _autoConnectionCts?.Dispose();
        _connectionLifecycleLock.Dispose();
    }
}
