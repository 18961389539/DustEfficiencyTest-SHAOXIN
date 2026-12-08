using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;

namespace DustEfficiencyTest.Wpf.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int ReconnectDelaySeconds = 2;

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

    private readonly DataAcquisitionService _acquisitionService;
    private readonly ITestDataRepository _repository;
    private readonly DataExportService _exportService;
    private readonly IDialogService _dialogService;
    private readonly IDispatcherService _dispatcher;

    private readonly Dictionary<int, LineSeries> _pressureSeriesByCycle = new();
    private readonly Dictionary<int, LineSeries> _voltageSeriesByCycle = new();
    private readonly Dictionary<int, LineSeries> _currentSeriesByCycle = new();
    private readonly Dictionary<int, LineSeries> _powerSeriesByCycle = new();
    private readonly List<Axis> _sharedPlotXAxes = new();
    private readonly Dictionary<PlotModel, LineAnnotation> _plotCursorAnnotations = new();

    private readonly List<MeasurementSample> _activeSamples = new();
    private readonly List<MeasurementSample> _pendingDbBatch = new();
    private readonly object _persistenceSync = new();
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

    public PlotModel PressurePlotModel { get; }
    public PlotModel VoltagePlotModel { get; }
    public PlotModel CurrentPlotModel { get; }
    public PlotModel PowerPlotModel { get; }

    public AddressChannelViewModel TriggerChannel { get; }
    public AddressChannelViewModel CycleCountChannel { get; }
    public AddressChannelViewModel DistanceChannel { get; }
    public AddressChannelViewModel PressureChannel { get; }
    public AddressChannelViewModel VoltageChannel { get; }
    public AddressChannelViewModel CurrentChannel { get; }
    public AddressChannelViewModel PowerChannel { get; }
    public AddressChannelViewModel ScaleChannel { get; }
    public AddressChannelViewModel StartPositionChannel { get; }
    public AddressChannelViewModel EndPositionChannel { get; }
    public AddressChannelViewModel DustWeightChannel { get; }
    public AddressChannelViewModel BinEmptyWeightChannel { get; }
    public AddressChannelViewModel BinAfterWeightChannel { get; }

    public IReadOnlyList<XinjePlcSeries> PlcSeriesOptions { get; } = Enum.GetValues<XinjePlcSeries>();
    public IReadOnlyList<ByteOrder32> ByteOrderOptions { get; } = Enum.GetValues<ByteOrder32>();
    public IReadOnlyList<string> HistoryDateFilterOptions { get; } = ["全部日期", "今天", "最近 7 天", "最近 30 天"];
    public IReadOnlyList<string> HistorySortOptions { get; } = ["最新优先", "最早优先"];
    public IReadOnlyList<string> ActivityLogFilterOptions { get; } = ["全部", "信息", "警告", "错误"];

    public ObservableCollection<MeasurementSample> RecentSamples { get; } = new();
    public ObservableCollection<TestSessionSummary> HistorySessions { get; } = new();
    public ObservableCollection<TestSessionSummary> VisibleHistorySessions { get; } = new();
    public ObservableCollection<ActivityLogEntry> ActivityLogs { get; } = new();
    public ObservableCollection<ActivityLogEntry> VisibleActivityLogs { get; } = new();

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

    [ObservableProperty]
    private int _sampleIntervalMs = 100;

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
    private int _latestDistance;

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
    private float _dustWeight;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveDustWeight))]
    [NotifyPropertyChangedFor(nameof(DustAbilityPercent))]
    private float _binEmptyWeight;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveDustWeight))]
    [NotifyPropertyChangedFor(nameof(DustAbilityPercent))]
    private float _binAfterWeight;

    public float EffectiveDustWeight => Math.Max(0f, BinAfterWeight - BinEmptyWeight);
    public float DustAbilityPercent => DustWeight > 0f ? (float)Math.Round(EffectiveDustWeight / DustWeight * 100f, 2) : 0f;
    public bool IsDustWeightStepComplete => DustWeight > 0f;
    public bool IsBinEmptyWeightStepComplete => BinEmptyWeight > 0f;
    public bool IsBinAfterWeightStepComplete => BinAfterWeight > 0f;
    public bool IsWeighingComplete =>
        IsDustWeightStepComplete &&
        IsBinEmptyWeightStepComplete &&
        IsBinAfterWeightStepComplete;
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
        ? DustWeight.ToString("F2")
        : "—";
    public string EffectiveDustWeightResultText =>
        IsBinEmptyWeightStepComplete && IsBinAfterWeightStepComplete
            ? EffectiveDustWeight.ToString("F2")
            : "—";
    public string DustAbilityPercentResultText => IsWeighingComplete
        ? DustAbilityPercent.ToString("F2")
        : "—";
    public string IpAddressValidationMessage => string.IsNullOrWhiteSpace(IpAddress)
        ? "PLC IP 地址不能为空"
        : IPAddress.TryParse(IpAddress.Trim(), out _)
            ? string.Empty
            : "请输入有效的 IPv4 或 IPv6 地址";
    public string PortValidationMessage => Port is >= 1 and <= 65535
        ? string.Empty
        : "通讯端口必须在 1~65535 之间";
    public string SlaveIdValidationMessage => SlaveId is >= 1 and <= 247
        ? string.Empty
        : "从站号必须在 1~247 之间";
    public string SampleIntervalValidationMessage => SampleIntervalMs is >= 20 and <= 60000
        ? string.Empty
        : "采集间隔必须在 20~60000 ms 之间";
    public bool HasIpAddressValidationError => IpAddressValidationMessage.Length > 0;
    public bool HasPortValidationError => PortValidationMessage.Length > 0;
    public bool HasSlaveIdValidationError => SlaveIdValidationMessage.Length > 0;
    public bool HasSampleIntervalValidationError => SampleIntervalValidationMessage.Length > 0;
    public bool IsSettingsConfigurationValid => SettingsValidationErrorCount == 0;
    public string SettingsValidationSummary => IsSettingsConfigurationValid
        ? "配置有效"
        : $"{SettingsValidationErrorCount} 项配置错误";
    public string SettingsDirtyStatusText => IsSettingsDirty
        ? "有未保存修改"
        : "当前配置已保存";
    public string SaveAndApplyButtonText => IsSavingSettings
        ? "保存中..."
        : "保存并应用";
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
        AcquisitionState.Acquiring => "等待进入有效位置区间",
        _ when CollectedSampleCount > 0 && CurrentSessionTitle.Contains("历史", StringComparison.Ordinal) =>
            "该记录没有有效区间数据",
        _ => "等待 PLC 触发"
    };
    public string ChartEmptyStateDetail => AcquisitionState switch
    {
        AcquisitionState.Error => "通讯恢复后将自动重连并继续监听",
        AcquisitionState.Disconnected or AcquisitionState.Connecting => "连接成功后自动开始监听触发信号",
        AcquisitionState.Acquiring => $"当前数据需严格位于 {LatestStartPosition} 与 {LatestEndPosition} mm 之间",
        _ => "触发后将同时绘制压力、电压、电流和功率曲线"
    };
    public bool IsChartHoverVisible => ChartHoverSample is not null && !IsChartEmpty;
    public string ChartHoverSummaryText => ChartHoverSample is { } sample
        ? $"第 {sample.CycleNumber} 次  ·  距离 {sample.Distance} mm  ·  压力 {sample.Pressure:F2} N  ·  电压 {sample.Voltage:F2} V  ·  电流 {sample.Current:F2} A  ·  功率 {sample.Power:F2} W"
        : string.Empty;
    public bool HasSelectedHistorySelection => SelectedHistorySession is not null;
    public bool HasNoVisibleHistorySessions => VisibleHistorySessions.Count == 0;
    public string HistoryResultCountText => $"{VisibleHistorySessions.Count}/{HistorySessions.Count} 条";
    public string ActivityLogResultCountText => $"{VisibleActivityLogs.Count}/{ActivityLogs.Count} 条";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    private int _latestStartPosition;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    private int _latestEndPosition;

    [ObservableProperty]
    private bool _latestInPositionRange;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChartEmpty))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(ChartEmptyStateDetail))]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportExcelCommand))]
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
    private int _settingsValidationErrorCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChartHoverVisible))]
    [NotifyPropertyChangedFor(nameof(ChartHoverSummaryText))]
    private MeasurementSample? _chartHoverSample;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveAndApplyConfigCommand))]
    [NotifyPropertyChangedFor(nameof(SaveAndApplyButtonText))]
    private bool _isSavingSettings;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestSettingsConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestSettingsReadOnceCommand))]
    private bool _isRunningSettingsProbe;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsProbeFailed))]
    private bool _settingsProbeHasResult;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsProbeFailed))]
    private bool _settingsProbeSucceeded;

    [ObservableProperty]
    private string _settingsProbeMessage = "使用当前未保存配置进行独立连接测试，不会中断主连接。";

    [ObservableProperty]
    private string _selectedActivityLogFilter = "全部";

    [ObservableProperty]
    private bool _autoScrollActivityLogs = true;

    [ObservableProperty]
    private bool _settingsSaveSucceeded;

    [ObservableProperty]
    private string _settingsFeedbackMessage = "配置有效，当前没有未保存修改。";

    [ObservableProperty]
    private string _dustWeightSourceText = "待录入";

    [ObservableProperty]
    private string _binEmptyWeightSourceText = "待录入";

    [ObservableProperty]
    private string _binAfterWeightSourceText = "待录入";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadHistorySessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportHistoryCsvCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportHistoryExcelCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteHistorySessionCommand))]
    [NotifyPropertyChangedFor(nameof(HasSelectedHistorySelection))]
    private TestSessionSummary? _selectedHistorySession;

    [ObservableProperty]
    private int? _loadedHistorySessionId;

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
        IDispatcherService dispatcher)
    {
        _acquisitionService = acquisitionService;
        _repository = repository;
        _exportService = exportService;
        _dialogService = dialogService;
        _dispatcher = dispatcher;

        TriggerChannel = new AddressChannelViewModel(
            "压力允许采集", "D3002", PlcDataType.Int32, requireHoldingRegister: false);
        CycleCountChannel = new AddressChannelViewModel(
            "吸尘次数",
            "D3000",
            PlcDataType.UInt32,
            requireHoldingRegister: true,
            availableDataTypes: new[] { PlcDataType.Int16, PlcDataType.UInt16, PlcDataType.Int32, PlcDataType.UInt32 });
        DistanceChannel = new AddressChannelViewModel(
            "吸尘器距离", "D3004", PlcDataType.Int32, requireHoldingRegister: true);
        PressureChannel = new AddressChannelViewModel(
            "压力实时值", "D3006", PlcDataType.Float32, requireHoldingRegister: true);
        VoltageChannel = new AddressChannelViewModel(
            "电压", "D3008", PlcDataType.Float32, requireHoldingRegister: true);
        CurrentChannel = new AddressChannelViewModel(
            "电流", "D3010", PlcDataType.Float32, requireHoldingRegister: true);
        PowerChannel = new AddressChannelViewModel(
            "功率", "D3012", PlcDataType.Float32, requireHoldingRegister: true);
        ScaleChannel = new AddressChannelViewModel(
            "电子秤", "D3014", PlcDataType.Float32, requireHoldingRegister: true);
        StartPositionChannel = new AddressChannelViewModel(
            "采集起始位置",
            "D3016",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: new[] { PlcDataType.Int16, PlcDataType.UInt16, PlcDataType.Int32, PlcDataType.UInt32 });
        EndPositionChannel = new AddressChannelViewModel(
            "采集结束位置",
            "D3018",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: new[] { PlcDataType.Int16, PlcDataType.UInt16, PlcDataType.Int32, PlcDataType.UInt32 });
        DustWeightChannel = new AddressChannelViewModel(
            "灰尘称重",
            string.Empty,
            PlcDataType.Float32,
            requireHoldingRegister: true,
            allowEmpty: true);
        BinEmptyWeightChannel = new AddressChannelViewModel(
            "尘桶净重称重",
            string.Empty,
            PlcDataType.Float32,
            requireHoldingRegister: true,
            allowEmpty: true);
        BinAfterWeightChannel = new AddressChannelViewModel(
            "尘桶吸尘后称重",
            string.Empty,
            PlcDataType.Float32,
            requireHoldingRegister: true,
            allowEmpty: true);

        PressurePlotModel = CreatePlotModel("距离 - 压力曲线", "距离 (mm)", "压力 (N)");
        VoltagePlotModel = CreatePlotModel("距离 - 电压曲线", "距离 (mm)", "电压 (V)");
        CurrentPlotModel = CreatePlotModel("距离 - 电流曲线", "距离 (mm)", "电流 (A)");
        PowerPlotModel = CreatePlotModel("距离 - 功率曲线", "距离 (mm)", "功率 (W)");
        InitializeSharedPlotInteractions();

        _acquisitionService.StateChanged += OnAcquisitionStateChanged;
        _acquisitionService.TriggerValueUpdated += OnTriggerValueUpdated;
        _acquisitionService.SessionStarted += OnSessionStarted;
        _acquisitionService.SessionResumed += OnSessionResumed;
        _acquisitionService.CycleStarted += OnCycleStarted;
        _acquisitionService.CycleCompleted += OnCycleCompleted;
        _acquisitionService.SampleReceived += OnSampleReceived;
        _acquisitionService.SessionCompleted += OnSessionCompleted;
        _acquisitionService.ErrorOccurred += OnErrorOccurred;
        SubscribeToSettingsEditorChanges();
        RefreshSettingsEditorState();
    }

    partial void OnSelectedPlcSeriesChanged(XinjePlcSeries value)
    {
        TriggerChannel.SetPlcSeries(value);
        CycleCountChannel.SetPlcSeries(value);
        DistanceChannel.SetPlcSeries(value);
        PressureChannel.SetPlcSeries(value);
        VoltageChannel.SetPlcSeries(value);
        CurrentChannel.SetPlcSeries(value);
        PowerChannel.SetPlcSeries(value);
        ScaleChannel.SetPlcSeries(value);
        StartPositionChannel.SetPlcSeries(value);
        EndPositionChannel.SetPlcSeries(value);
        DustWeightChannel.SetPlcSeries(value);
        BinEmptyWeightChannel.SetPlcSeries(value);
        BinAfterWeightChannel.SetPlcSeries(value);
        RefreshSettingsEditorState();
    }

    partial void OnIpAddressChanged(string value) => RefreshSettingsEditorState();
    partial void OnPortChanged(int value) => RefreshSettingsEditorState();
    partial void OnSlaveIdChanged(byte value) => RefreshSettingsEditorState();
    partial void OnSelectedByteOrderChanged(ByteOrder32 value) => RefreshSettingsEditorState();
    partial void OnSampleIntervalMsChanged(int value) => RefreshSettingsEditorState();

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
                BinAfterWeight = BinAfterWeight
            };
        }

        if (_lastCompletedSessionSummary is not null)
        {
            _lastCompletedSessionSummary = _lastCompletedSessionSummary with
            {
                DustWeight = DustWeight,
                BinEmptyWeight = BinEmptyWeight,
                BinAfterWeight = BinAfterWeight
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
        AppendLog($"系统已初始化，目标PLC {settings.IpAddress}:{settings.Port}，采集间隔 {settings.SampleIntervalMs}ms，开始自动连接并监听。");
        StartAutoConnectionSupervisor();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        _isSettingsDialogOpen = true;
        SettingsSaveSucceeded = false;
        SettingsProbeHasResult = false;
        SettingsProbeSucceeded = false;
        SettingsProbeMessage = "使用当前未保存配置进行独立连接测试，不会中断主连接。";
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
            SettingsFeedbackMessage = $"保存失败：{error}";
            _dialogService.ShowError("配置无效", error!);
            return;
        }

        IsSavingSettings = true;
        SettingsSaveSucceeded = false;
        SettingsFeedbackMessage = "正在保存配置并重新连接 PLC...";
        try
        {
            await _repository.SaveSettingsAsync(settings);
            _savedSettings = settings.Clone();
            ApplySettingsToViewModel(settings);
            _acquisitionService.UpdateSettings(settings);
            UpdatePlotAxisTitles(settings);
            AppendLog($"已保存PLC配置：IP={settings.IpAddress}:{settings.Port}, 间隔={settings.SampleIntervalMs}ms, 次数={settings.CycleCountAddress}, 触发={settings.TriggerAddress}, 距离={settings.DistanceAddress}, 压力={settings.PressureAddress}, 电压={settings.VoltageAddress}, 电流={settings.CurrentAddress}, 功率={settings.PowerAddress}, 电子秤={settings.ScaleAddress}, 起始位置={settings.StartPositionAddress}, 结束位置={settings.EndPositionAddress}。");
            await SwitchModeAndReconnectAsync(persistUseSimulator: false);

            SettingsSaveSucceeded = true;
            SettingsFeedbackMessage = "配置已保存并应用，系统正在自动重新连接。";
            SetStatusMessage("配置已保存并应用，正在按新参数自动重新连接...", UiMessageSeverity.Info);
        }
        catch (Exception ex)
        {
            SettingsSaveSucceeded = false;
            SettingsFeedbackMessage = $"保存或应用失败：{ex.Message}";
            _dialogService.ShowError("保存失败", ex.Message);
        }
        finally
        {
            IsSavingSettings = false;
            RefreshSettingsEditorState(preserveFeedback: true);
        }
    }

    private bool CanSaveAndApplyConfig() =>
        !IsSavingSettings && IsSettingsConfigurationValid;

    [RelayCommand(CanExecute = nameof(CanRunSettingsProbe))]
    private Task TestSettingsConnectionAsync() => RunSettingsProbeAsync(readOnce: false);

    [RelayCommand(CanExecute = nameof(CanRunSettingsProbe))]
    private Task TestSettingsReadOnceAsync() => RunSettingsProbeAsync(readOnce: true);

    private async Task RunSettingsProbeAsync(bool readOnce)
    {
        RefreshSettingsEditorState();
        if (!TryBuildSettings(out var settings, out var error))
        {
            SettingsProbeHasResult = true;
            SettingsProbeSucceeded = false;
            SettingsProbeMessage = $"无法开始测试：{error}";
            return;
        }

        IsRunningSettingsProbe = true;
        SettingsProbeHasResult = false;
        SettingsProbeSucceeded = false;
        SettingsProbeMessage = readOnce
            ? "正在连接 PLC 并读取一次数据..."
            : "正在测试 PLC 连接...";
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
                        $"读取成功：触发={result.TriggerValue}，次数={result.CycleCount}，距离={result.Distance} mm，" +
                        $"压力={result.Pressure:F2} N，电压={result.Voltage:F2} V，电流={result.Current:F2} A，" +
                        $"功率={result.Power:F2} W，秤={result.ScaleWeight:F2} g";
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
                        ? "模拟 PLC 连接测试成功。"
                        : $"连接成功：{settings.IpAddress}:{settings.Port}";
                });
            }
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                SettingsProbeSucceeded = false;
                SettingsProbeHasResult = true;
                SettingsProbeMessage = $"测试失败：{ex.Message}";
            });
        }
        finally
        {
            _dispatcher.Invoke(() => IsRunningSettingsProbe = false);
        }
    }

    private bool CanRunSettingsProbe() =>
        !IsRunningSettingsProbe && IsSettingsConfigurationValid;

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
            SettingsProbeHasResult = false;
            SettingsProbeSucceeded = false;
            SettingsProbeMessage = "使用当前已保存配置进行独立连接测试，不会中断主连接。";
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
            SetStatusMessage($"自动仿真启动失败: {ex.Message}", UiMessageSeverity.Error);
            _dialogService.ShowError("自动仿真失败", ex.Message);
            StartAutoConnectionSupervisor();
        }
    }

    private bool CanRunAutoSimulation() => AcquisitionState != AcquisitionState.Acquiring;

    private bool CanUseSimulatorTrigger() =>
        UseSimulator && AcquisitionState is AcquisitionState.ConnectedIdle or AcquisitionState.MonitoringTrigger or AcquisitionState.Acquiring;

    [RelayCommand]
    private async Task WeighDustAsync()
    {
        await CaptureWeightAsync(
            "灰尘称重",
            DustWeightChannel,
            val => DustWeight = val,
            source => DustWeightSourceText = source);
    }

    [RelayCommand]
    private async Task WeighBinEmptyAsync()
    {
        await CaptureWeightAsync(
            "尘桶净重称重",
            BinEmptyWeightChannel,
            val => BinEmptyWeight = val,
            source => BinEmptyWeightSourceText = source);
    }

    [RelayCommand]
    private async Task WeighBinAfterAsync()
    {
        await CaptureWeightAsync(
            "尘桶吸尘后称重",
            BinAfterWeightChannel,
            val => BinAfterWeight = val,
            source => BinAfterWeightSourceText = source);
    }

    private async Task CaptureWeightAsync(
        string stepLabel,
        AddressChannelViewModel channel,
        Action<float> applyValue,
        Action<string> applySource)
    {
        try
        {
            if (!channel.IsValid)
            {
                _dialogService.ShowError("称重地址无效", $"{stepLabel}配置的 PLC 地址无效: {channel.ValidationError}");
                return;
            }

            float weight;
            string source;
            if (_acquisitionService.IsConnected)
            {
                weight = await _acquisitionService.ReadWeightChannelAsync(channel.AddressText, channel.DataType);
                source = UseSimulator ? "模拟 PLC" : "PLC 读取";
            }
            else if (string.IsNullOrWhiteSpace(channel.AddressText) && LatestScaleWeight > 0)
            {
                weight = (float)Math.Round(LatestScaleWeight, 2);
                source = "当前秤值";
            }
            else
            {
                SetStatusMessage(
                    $"PLC 尚未连接，请连接后称重或直接手动输入{stepLabel}",
                    UiMessageSeverity.Warning);
                AppendLog(
                    $"[称重] {stepLabel}跳过自动读取：PLC 尚未连接。",
                    UiMessageSeverity.Warning);
                return;
            }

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
                $"{stepLabel}已记录: {weight:F2} g（有效灰尘 {EffectiveDustWeight:F2} g，吸尘率 {DustAbilityPercent:F2}%）",
                UiMessageSeverity.Info);
            AppendLog($"[称重] {stepLabel}: {weight:F2} g");
        }
        catch (Exception ex)
        {
            SetStatusMessage($"{stepLabel}读取失败: {ex.Message}", UiMessageSeverity.Error);
            AppendLog($"[称重] {stepLabel}失败: {ex.Message}", UiMessageSeverity.Error);
            _dialogService.ShowError("称重失败", $"{stepLabel}读取 PLC 失败: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ResetZoom()
    {
        PressurePlotModel.ResetAllAxes();
        VoltagePlotModel.ResetAllAxes();
        CurrentPlotModel.ResetAllAxes();
        PowerPlotModel.ResetAllAxes();

        PressurePlotModel.InvalidatePlot(false);
        VoltagePlotModel.InvalidatePlot(false);
        CurrentPlotModel.InvalidatePlot(false);
        PowerPlotModel.InvalidatePlot(false);
    }

    [RelayCommand]
    private void ClearCharts()
    {
        var clearedPointCount = _activeSamples.Count;
        var clearedCurveCount = ActiveCurveCount;
        _acquisitionService.ResetSessionTracking();
        _lastCompletedDbSessionId = null;
        _lastCompletedSessionSummary = null;
        ClearPlotData();
        _activeSamples.Clear();
        RecentSamples.Clear();
        CollectedSampleCount = 0;
        CurrentCycleNumber = 0;
        ActiveCurveCount = 0;
        TargetCycleCount = 0;
        CompletedCycleCount = 0;
        LoadedHistorySessionId = null;
        CurrentSessionTitle = "已清空视图";
        SetStatusMessage(
            $"已清空曲线视图：{clearedCurveCount} 条曲线，{clearedPointCount} 个采样点",
            UiMessageSeverity.Info);
        AppendLog(
            $"已清空曲线视图，移除 {clearedCurveCount} 条曲线和 {clearedPointCount} 个采样点。",
            UiMessageSeverity.Info);
    }

    [RelayCommand(CanExecute = nameof(CanExportCurrent))]
    private async Task ExportCsvAsync()
    {
        await ExportSessionInternalAsync(_activeSessionSummary, _activeSamples.ToList(), isExcel: false);
    }

    [RelayCommand(CanExecute = nameof(CanExportCurrent))]
    private async Task ExportExcelAsync()
    {
        await ExportSessionInternalAsync(_activeSessionSummary, _activeSamples.ToList(), isExcel: true);
    }

    private bool CanExportCurrent() => CollectedSampleCount > 0;

    [RelayCommand]
    private async Task RefreshHistoryAsync()
    {
        await RefreshHistoryCoreAsync();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private async Task LoadHistorySessionAsync()
    {
        if (SelectedHistorySession is null)
        {
            return;
        }

        var (session, samples) = await _repository.GetSessionSamplesAsync(SelectedHistorySession.Id);
        if (session is null)
        {
            return;
        }

        LoadSamplesIntoCharts(session, samples);
        LoadedHistorySessionId = session.Id;
        SetStatusMessage($"已加载历史记录: {session.SessionName} ({samples.Count} 点)", UiMessageSeverity.Info);
        AppendLog($"已加载历史测试 [{session.SessionName}]，共 {samples.Count} 个数据点。");
    }

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private async Task ExportHistoryCsvAsync()
    {
        if (SelectedHistorySession is null)
        {
            return;
        }

        var (session, samples) = await _repository.GetSessionSamplesAsync(SelectedHistorySession.Id);
        if (session is not null)
        {
            await ExportSessionInternalAsync(session, samples, isExcel: false);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private async Task ExportHistoryExcelAsync()
    {
        if (SelectedHistorySession is null)
        {
            return;
        }

        var (session, samples) = await _repository.GetSessionSamplesAsync(SelectedHistorySession.Id);
        if (session is not null)
        {
            await ExportSessionInternalAsync(session, samples, isExcel: true);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedHistory))]
    private async Task DeleteHistorySessionAsync()
    {
        if (SelectedHistorySession is null)
        {
            return;
        }

        if (!_dialogService.Confirm("确认删除", $"确定要删除历史测试“{SelectedHistorySession.SessionName}”及其所有采集点吗？"))
        {
            return;
        }

        var id = SelectedHistorySession.Id;
        if (LoadedHistorySessionId == id)
        {
            LoadedHistorySessionId = null;
        }
        await _repository.DeleteSessionAsync(id);
        await RefreshHistoryCoreAsync();
        AppendLog($"已删除历史测试记录 (ID={id})。");
    }

    private bool HasSelectedHistory() => SelectedHistorySession is not null;

    private async Task ExportSessionInternalAsync(
        TestSessionSummary? session,
        IReadOnlyList<MeasurementSample> samples,
        bool isExcel)
    {
        if (samples.Count == 0)
        {
            _dialogService.ShowInfo("提示", "当前没有可导出的数据。");
            return;
        }

        var summary = session ?? BuildFallbackSummary(samples.Count);
        var ext = isExcel ? "xlsx" : "csv";
        var filter = isExcel ? "Excel 工作簿 (*.xlsx)|*.xlsx" : "CSV 文件 (*.csv)|*.csv";
        var defaultName = $"{summary.SessionName}.{ext}";
        var filePath = _dialogService.ShowSaveFileDialog(isExcel ? "导出为 Excel" : "导出为 CSV", filter, defaultName);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            if (isExcel)
            {
                await _exportService.ExportToExcelAsync(filePath, summary, samples);
            }
            else
            {
                await _exportService.ExportToCsvAsync(filePath, summary, samples);
            }

            SetStatusMessage(
                $"已导出 {samples.Count} 条数据至 {filePath}",
                UiMessageSeverity.Info);
            AppendLog($"导出成功: {filePath}");
            _dialogService.ShowInfo("导出成功", $"成功导出 {samples.Count} 条测试数据！\n路径: {filePath}");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("导出失败", $"导出文件时发生错误: {ex.Message}");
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
        ScaleAddress: ScaleChannel.AddressText,
        StartPositionAddress: StartPositionChannel.AddressText,
        EndPositionAddress: EndPositionChannel.AddressText,
        DustWeight: DustWeight,
        BinEmptyWeight: BinEmptyWeight,
        BinAfterWeight: BinAfterWeight);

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
        _dispatcher.Invoke(() =>
        {
            CurrentTriggerValue = value;
            LastDataReceivedAt = DateTime.Now;
        });
    }

    private void OnSessionStarted(object? sender, AcquisitionSessionStartedEventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            _activeSamples.Clear();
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
            var created = await _repository.CreateSessionAsync(
                e.StartTime,
                e.SettingsSnapshot,
                e.TargetCycleCount,
                DustWeight,
                BinEmptyWeight,
                BinAfterWeight).ConfigureAwait(false);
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
        });
    }

    private void OnSampleReceived(object? sender, MeasurementSample sample)
    {
        QueuePersistence(() => PersistSampleBufferedAsync(sample));

        _dispatcher.Invoke(() =>
        {
            _activeSamples.Add(sample);
            RecentSamples.Insert(0, sample);
            if (RecentSamples.Count > 200)
            {
                RecentSamples.RemoveAt(RecentSamples.Count - 1);
            }

            LatestDistance = sample.Distance;
            LatestPressure = sample.Pressure;
            LatestVoltage = sample.Voltage;
            LatestCurrent = sample.Current;
            LatestPower = sample.Power;
            LatestScaleWeight = sample.ScaleWeight;
            LatestStartPosition = sample.StartPosition;
            LatestEndPosition = sample.EndPosition;
            LatestInPositionRange = sample.IsInPositionRange;
            LastDataReceivedAt = sample.Timestamp;
            CurrentCycleNumber = sample.CycleNumber;
            CollectedSampleCount = _activeSamples.Count;

            AddSampleToPlots(sample);
            ActiveCurveCount = _pressureSeriesByCycle.Count;
            SetStatusMessage(
                sample.IsInPositionRange
                    ? $"正在采集第 {sample.CycleNumber} 次曲线 (同图共 {ActiveCurveCount} 条)"
                    : $"第 {sample.CycleNumber} 次等待进入有效位置区间 ({sample.StartPosition} < {sample.Distance} < {sample.EndPosition})",
                UiMessageSeverity.Info);

            InvalidateAllPlots();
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
            if (_pendingDbBatch.Count >= 10)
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
        QueuePersistence(() => HandleSessionCompletedAsync(e));
    }

    private async Task HandleSessionCompletedAsync(AcquisitionSessionCompletedEventArgs e)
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
                CompletedCycleCount = e.CompletedCycleCount;
                TargetCycleCount = e.TargetCycleCount;
                SetStatusMessage(
                    $"本轮采集已保存：共 {ActiveCurveCount} 条曲线，{e.SampleCount} 点（继续监听下次触发）",
                    UiMessageSeverity.Info);
                AppendLog(
                    $"采集暂停/结束并已保存：当前共 {e.CompletedCycleCount} 次（{e.SampleCount} 点）。若次数递增将继续同图叠加；若次数重置将开启新测试。");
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
        }).ConfigureAwait(false);
    }

    private void RebuildVisibleHistorySessions()
    {
        IEnumerable<TestSessionSummary> items = HistorySessions;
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
    }

    private void LoadSamplesIntoCharts(TestSessionSummary session, IReadOnlyList<MeasurementSample> samples)
    {
        _activeSessionSummary = session;
        _activeSamples.Clear();
        _activeSamples.AddRange(samples);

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
        InvalidateAllPlots();
    }

    private void NotifyWeighingStateChanged()
    {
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
    }

    private void ClearPlotData()
    {
        ClearChartHover();
        PressurePlotModel.Series.Clear();
        VoltagePlotModel.Series.Clear();
        CurrentPlotModel.Series.Clear();
        PowerPlotModel.Series.Clear();
        _pressureSeriesByCycle.Clear();
        _voltageSeriesByCycle.Clear();
        _currentSeriesByCycle.Clear();
        _powerSeriesByCycle.Clear();
        SetLegendVisibility(PressurePlotModel, false);
        SetLegendVisibility(VoltagePlotModel, false);
        SetLegendVisibility(CurrentPlotModel, false);
        SetLegendVisibility(PowerPlotModel, false);
        InvalidateAllPlots();
    }

    private void AddSampleToPlots(MeasurementSample sample)
    {
        if (!sample.IsInPositionRange)
        {
            return;
        }

        GetOrCreateCycleSeries(PressurePlotModel, _pressureSeriesByCycle, sample.CycleNumber, "压力", "N")
            .Points.Add(new DataPoint(sample.Distance, sample.Pressure));
        GetOrCreateCycleSeries(VoltagePlotModel, _voltageSeriesByCycle, sample.CycleNumber, "电压", "V")
            .Points.Add(new DataPoint(sample.Distance, sample.Voltage));
        GetOrCreateCycleSeries(CurrentPlotModel, _currentSeriesByCycle, sample.CycleNumber, "电流", "A")
            .Points.Add(new DataPoint(sample.Distance, sample.Current));
        GetOrCreateCycleSeries(PowerPlotModel, _powerSeriesByCycle, sample.CycleNumber, "功率", "W")
            .Points.Add(new DataPoint(sample.Distance, sample.Power));
    }

    private static LineSeries GetOrCreateCycleSeries(
        PlotModel model,
        IDictionary<int, LineSeries> seriesByCycle,
        int cycleNumber,
        string metricName,
        string unit)
    {
        if (seriesByCycle.TryGetValue(cycleNumber, out var existing))
        {
            return existing;
        }

        var color = CycleColors[(Math.Max(1, cycleNumber) - 1) % CycleColors.Length];
        var series = new LineSeries
        {
            Title = $"第 {cycleNumber} 次",
            Color = color,
            StrokeThickness = 2.0,
            MarkerType = MarkerType.Circle,
            MarkerSize = 2.5,
            MarkerFill = color,
            CanTrackerInterpolatePoints = false,
            TrackerFormatString = $"{{0}}\n距离: {{2:F2}} mm\n{metricName}: {{4:F2}} {unit}"
        };

        model.Series.Add(series);
        SetLegendVisibility(model, model.Series.Count > 1);
        seriesByCycle.Add(cycleNumber, series);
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
        foreach (var model in new[] { PressurePlotModel, VoltagePlotModel, CurrentPlotModel, PowerPlotModel })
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

        var nearest = _activeSamples
            .Where(sample => sample.IsInPositionRange)
            .OrderBy(sample => Math.Abs(sample.Distance - distance))
            .ThenByDescending(sample => sample.CycleNumber)
            .ThenByDescending(sample => sample.SampleIndex)
            .FirstOrDefault();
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
        VoltagePlotModel.InvalidatePlot(true);
        CurrentPlotModel.InvalidatePlot(true);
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
            VoltagePlotModel,
            "距离 (mm)",
            "电压 (V)",
            $"PLC 地址: {settings.DistanceAddress}",
            $"PLC 地址: {settings.VoltageAddress}");
        SetAxesTitle(
            CurrentPlotModel,
            "距离 (mm)",
            "电流 (A)",
            $"PLC 地址: {settings.DistanceAddress}",
            $"PLC 地址: {settings.CurrentAddress}");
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
        var validationErrors = GetSettingsValidationErrors();

        SettingsValidationErrorCount = validationErrors.Count;
        IsSettingsDirty = _savedSettings is not null && !AreSettingsEquivalent(draft, _savedSettings);
        if (SettingsValidationErrorCount > 0 || IsSettingsDirty)
        {
            SettingsSaveSucceeded = false;
            if (!IsRunningSettingsProbe)
            {
                if (SettingsProbeHasResult)
                {
                    SettingsProbeMessage = "配置已修改，请重新测试连接。";
                }
                SettingsProbeHasResult = false;
                SettingsProbeSucceeded = false;
            }
        }

        OnPropertyChanged(nameof(IpAddressValidationMessage));
        OnPropertyChanged(nameof(PortValidationMessage));
        OnPropertyChanged(nameof(SlaveIdValidationMessage));
        OnPropertyChanged(nameof(SampleIntervalValidationMessage));
        OnPropertyChanged(nameof(HasIpAddressValidationError));
        OnPropertyChanged(nameof(HasPortValidationError));
        OnPropertyChanged(nameof(HasSlaveIdValidationError));
        OnPropertyChanged(nameof(HasSampleIntervalValidationError));

        if (!preserveFeedback && !IsSavingSettings)
        {
            SettingsFeedbackMessage = SettingsValidationErrorCount > 0
                ? $"请修正 {SettingsValidationErrorCount} 项配置后再保存。"
                : IsSettingsDirty
                    ? "配置已修改，保存后将自动重连 PLC。"
                    : SettingsSaveSucceeded
                        ? "配置已保存并应用。"
                        : "配置有效，当前没有未保存修改。";
        }

        SaveAndApplyConfigCommand.NotifyCanExecuteChanged();
        TestSettingsConnectionCommand.NotifyCanExecuteChanged();
        TestSettingsReadOnceCommand.NotifyCanExecuteChanged();
    }

    private List<string> GetSettingsValidationErrors()
    {
        var errors = new List<string>();
        if (HasIpAddressValidationError)
        {
            errors.Add(IpAddressValidationMessage);
        }
        if (HasPortValidationError)
        {
            errors.Add(PortValidationMessage);
        }
        if (HasSlaveIdValidationError)
        {
            errors.Add(SlaveIdValidationMessage);
        }
        if (HasSampleIntervalValidationError)
        {
            errors.Add(SampleIntervalValidationMessage);
        }

        errors.AddRange(GetSettingsAddressChannels()
            .Where(channel => !channel.IsValid)
            .Select(channel => $"{channel.Label}: {channel.ValidationError}"));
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
        ScaleChannel,
        StartPositionChannel,
        EndPositionChannel,
        DustWeightChannel,
        BinEmptyWeightChannel,
        BinAfterWeightChannel
    ];

    private AcquisitionSettings BuildSettingsSnapshot() => new()
    {
        IpAddress = IpAddress.Trim(),
        Port = Port,
        SlaveId = SlaveId,
        PlcSeries = SelectedPlcSeries,
        ByteOrder = SelectedByteOrder,
        SampleIntervalMs = SampleIntervalMs,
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
        ScaleAddress = ScaleChannel.AddressText.Trim(),
        ScaleDataType = ScaleChannel.DataType,
        StartPositionAddress = StartPositionChannel.AddressText.Trim(),
        StartPositionDataType = StartPositionChannel.DataType,
        EndPositionAddress = EndPositionChannel.AddressText.Trim(),
        EndPositionDataType = EndPositionChannel.DataType,
        DustWeightAddress = DustWeightChannel.AddressText.Trim(),
        DustWeightDataType = DustWeightChannel.DataType,
        BinEmptyWeightAddress = BinEmptyWeightChannel.AddressText.Trim(),
        BinEmptyWeightDataType = BinEmptyWeightChannel.DataType,
        BinAfterWeightAddress = BinAfterWeightChannel.AddressText.Trim(),
        BinAfterWeightDataType = BinAfterWeightChannel.DataType,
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
        left.SampleIntervalMs == right.SampleIntervalMs &&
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
        string.Equals(left.ScaleAddress, right.ScaleAddress, StringComparison.Ordinal) &&
        left.ScaleDataType == right.ScaleDataType &&
        string.Equals(left.StartPositionAddress, right.StartPositionAddress, StringComparison.Ordinal) &&
        left.StartPositionDataType == right.StartPositionDataType &&
        string.Equals(left.EndPositionAddress, right.EndPositionAddress, StringComparison.Ordinal) &&
        left.EndPositionDataType == right.EndPositionDataType &&
        string.Equals(left.DustWeightAddress, right.DustWeightAddress, StringComparison.Ordinal) &&
        left.DustWeightDataType == right.DustWeightDataType &&
        string.Equals(left.BinEmptyWeightAddress, right.BinEmptyWeightAddress, StringComparison.Ordinal) &&
        left.BinEmptyWeightDataType == right.BinEmptyWeightDataType &&
        string.Equals(left.BinAfterWeightAddress, right.BinAfterWeightAddress, StringComparison.Ordinal) &&
        left.BinAfterWeightDataType == right.BinAfterWeightDataType &&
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
            SampleIntervalMs = s.SampleIntervalMs;
            UseSimulator = s.UseSimulator;
        }
        finally
        {
            _suppressSimulatorAutoSwitch = false;
        }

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

        ScaleChannel.SetPlcSeries(s.PlcSeries);
        ScaleChannel.AddressText = s.ScaleAddress;
        ScaleChannel.DataType = s.ScaleDataType;

        StartPositionChannel.SetPlcSeries(s.PlcSeries);
        StartPositionChannel.AddressText = s.StartPositionAddress;
        StartPositionChannel.DataType = s.StartPositionDataType;

        EndPositionChannel.SetPlcSeries(s.PlcSeries);
        EndPositionChannel.AddressText = s.EndPositionAddress;
        EndPositionChannel.DataType = s.EndPositionDataType;

        DustWeightChannel.SetPlcSeries(s.PlcSeries);
        DustWeightChannel.AddressText = s.DustWeightAddress;
        DustWeightChannel.DataType = s.DustWeightDataType;

        BinEmptyWeightChannel.SetPlcSeries(s.PlcSeries);
        BinEmptyWeightChannel.AddressText = s.BinEmptyWeightAddress;
        BinEmptyWeightChannel.DataType = s.BinEmptyWeightDataType;

        BinAfterWeightChannel.SetPlcSeries(s.PlcSeries);
        BinAfterWeightChannel.AddressText = s.BinAfterWeightAddress;
        BinAfterWeightChannel.DataType = s.BinAfterWeightDataType;
        RefreshSettingsEditorState();
    }

    private void SetStatusMessage(string message, UiMessageSeverity severity)
    {
        StatusSeverity = severity;
        StatusMessage = message;
    }

    private void AppendLog(string message, UiMessageSeverity severity = UiMessageSeverity.Info)
    {
        ActivityLogs.Insert(0, new ActivityLogEntry(DateTime.Now, severity, message));
        if (ActivityLogs.Count > 100)
        {
            ActivityLogs.RemoveAt(ActivityLogs.Count - 1);
        }

        RebuildVisibleActivityLogs();
    }

    private void RebuildVisibleActivityLogs()
    {
        IEnumerable<ActivityLogEntry> entries = ActivityLogs;
        entries = SelectedActivityLogFilter switch
        {
            "信息" => entries.Where(entry => entry.Severity == UiMessageSeverity.Info),
            "警告" => entries.Where(entry => entry.Severity == UiMessageSeverity.Warning),
            "错误" => entries.Where(entry => entry.Severity == UiMessageSeverity.Error),
            _ => entries
        };

        VisibleActivityLogs.Clear();
        foreach (var entry in entries)
        {
            VisibleActivityLogs.Add(entry);
        }

        OnPropertyChanged(nameof(ActivityLogResultCountText));
    }

    private void QueuePersistence(Func<Task> operation)
    {
        lock (_persistenceSync)
        {
            var previous = _persistenceTail;
            _persistenceTail = RunPersistenceOperationAsync(previous, operation);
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
        await StopAutoConnectionSupervisorAsync().ConfigureAwait(false);
        await _acquisitionService.DisposeAsync().ConfigureAwait(false);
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
