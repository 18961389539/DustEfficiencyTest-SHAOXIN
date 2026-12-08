using System.Collections.ObjectModel;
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

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly OxyColor[] CycleColors =
    {
        OxyColor.Parse("#2563EB"),
        OxyColor.Parse("#DC2626"),
        OxyColor.Parse("#059669"),
        OxyColor.Parse("#D97706"),
        OxyColor.Parse("#7C3AED"),
        OxyColor.Parse("#0891B2"),
        OxyColor.Parse("#DB2777"),
        OxyColor.Parse("#4F46E5"),
        OxyColor.Parse("#65A30D"),
        OxyColor.Parse("#EA580C"),
        OxyColor.Parse("#0D9488"),
        OxyColor.Parse("#9333EA"),
        OxyColor.Parse("#E11D48"),
        OxyColor.Parse("#0284C7"),
        OxyColor.Parse("#CA8A04"),
        OxyColor.Parse("#334155")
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

    private readonly List<MeasurementSample> _activeSamples = new();
    private readonly List<MeasurementSample> _pendingDbBatch = new();
    private readonly object _persistenceSync = new();
    private Task _persistenceTail = Task.CompletedTask;

    private int? _activeDbSessionId;
    private int? _lastCompletedDbSessionId;
    private TestSessionSummary? _activeSessionSummary;
    private TestSessionSummary? _lastCompletedSessionSummary;
    private AcquisitionSettings? _savedSettings;
    private bool _isInitialized;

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

    public IReadOnlyList<XinjePlcSeries> PlcSeriesOptions { get; } = Enum.GetValues<XinjePlcSeries>();
    public IReadOnlyList<ByteOrder32> ByteOrderOptions { get; } = Enum.GetValues<ByteOrder32>();

    public ObservableCollection<MeasurementSample> RecentSamples { get; } = new();
    public ObservableCollection<TestSessionSummary> HistorySessions { get; } = new();
    public ObservableCollection<string> ActivityLogs { get; } = new();

    [ObservableProperty]
    private string _ipAddress = "192.168.6.6";

    [ObservableProperty]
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
    private bool _useSimulator;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartMonitoringCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopMonitoringCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimTriggerOnCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimTriggerOffCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimNextCycleCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunAutoSimulationCommand))]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    private AcquisitionState _acquisitionState = AcquisitionState.Disconnected;

    public bool IsDisconnected => AcquisitionState is AcquisitionState.Disconnected or AcquisitionState.Error;

    [ObservableProperty]
    private int _currentTriggerValue;

    [ObservableProperty]
    private int _currentCycleNumber;

    [ObservableProperty]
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
    private int _latestStartPosition;

    [ObservableProperty]
    private int _latestEndPosition;

    [ObservableProperty]
    private bool _latestInPositionRange;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportExcelCommand))]
    private int _collectedSampleCount;

    [ObservableProperty]
    private string _currentSessionTitle = "暂无测试数据";

    [ObservableProperty]
    private string _statusMessage = "就绪 - 请连接设备并开始监听";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadHistorySessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportHistoryCsvCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportHistoryExcelCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteHistorySessionCommand))]
    private TestSessionSummary? _selectedHistorySession;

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

        PressurePlotModel = CreatePlotModel("距离 - 压力曲线", "距离 (D3004)", "压力 (D3006)");
        VoltagePlotModel = CreatePlotModel("距离 - 电压曲线", "距离 (D3004)", "电压 (D3008)");
        CurrentPlotModel = CreatePlotModel("距离 - 电流曲线", "距离 (D3004)", "电流 (D3010)");
        PowerPlotModel = CreatePlotModel("距离 - 功率曲线", "距离 (D3004)", "功率 (D3012)");

        _acquisitionService.StateChanged += OnAcquisitionStateChanged;
        _acquisitionService.TriggerValueUpdated += OnTriggerValueUpdated;
        _acquisitionService.SessionStarted += OnSessionStarted;
        _acquisitionService.SessionResumed += OnSessionResumed;
        _acquisitionService.CycleStarted += OnCycleStarted;
        _acquisitionService.CycleCompleted += OnCycleCompleted;
        _acquisitionService.SampleReceived += OnSampleReceived;
        _acquisitionService.SessionCompleted += OnSessionCompleted;
        _acquisitionService.ErrorOccurred += OnErrorOccurred;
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
        AppendLog($"系统已初始化，默认PLC地址 {settings.IpAddress}:{settings.Port}，采集间隔 {settings.SampleIntervalMs}ms。");
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (!TryBuildSettings(out var settings, out var error))
        {
            _dialogService.ShowError("参数校验失败", error!);
            return;
        }

        try
        {
            StatusMessage = settings.UseSimulator
                ? "正在启动模拟PLC..."
                : $"正在连接PLC {settings.IpAddress}:{settings.Port} ...";

            await _repository.SaveSettingsAsync(settings);
            _savedSettings = settings.Clone();
            await _acquisitionService.ConnectAsync(settings);
            if (settings.UseSimulator)
            {
                SimulatorCycleCount = 1;
                _acquisitionService.SetSimulatorCycleCount(1);
            }
            UpdatePlotAxisTitles(settings);

            var modeName = settings.UseSimulator ? "模拟PLC" : $"信捷PLC ({settings.IpAddress}:{settings.Port})";
            StatusMessage = $"已连接 {modeName}";
            AppendLog($"已连接 {modeName}，点击“开始监听”后将监测 {settings.TriggerAddress} 触发信号。");
        }
        catch (Exception ex)
        {
            StatusMessage = $"连接失败: {ex.Message}";
            AppendLog($"连接失败: {ex.Message}");
            _dialogService.ShowError("PLC连接失败", $"无法连接到 {settings.IpAddress}:{settings.Port}\n\n详细信息: {ex.Message}");
        }
    }

    private bool CanConnect() => AcquisitionState is AcquisitionState.Disconnected or AcquisitionState.Error;

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        await _acquisitionService.DisconnectAsync();
        StatusMessage = "已断开PLC连接";
        AppendLog("已断开PLC连接。");
    }

    private bool CanDisconnect() => AcquisitionState != AcquisitionState.Disconnected;

    [RelayCommand(CanExecute = nameof(CanStartMonitoring))]
    private void StartMonitoring()
    {
        if (!TryBuildSettings(out var settings, out var error))
        {
            _dialogService.ShowError("参数校验失败", error!);
            return;
        }

        _acquisitionService.UpdateSettings(settings);
        UpdatePlotAxisTitles(settings);
        _acquisitionService.StartMonitoring();
        StatusMessage = $"正在监听触发地址 {settings.TriggerAddress}，按 {settings.CycleCountAddress} 次数叠加曲线";
        AppendLog(
            $"开始监听 {settings.TriggerAddress}：触发后将根据 {settings.CycleCountAddress} 数值自动分次叠加绘制曲线。");
    }

    private bool CanStartMonitoring() => AcquisitionState == AcquisitionState.ConnectedIdle;

    [RelayCommand(CanExecute = nameof(CanStopMonitoring))]
    private async Task StopMonitoringAsync()
    {
        await _acquisitionService.StopMonitoringAsync();
        StatusMessage = "已停止监听采集";
        AppendLog("已手动停止监听采集。");
    }

    private bool CanStopMonitoring() => AcquisitionState is AcquisitionState.MonitoringTrigger or AcquisitionState.Acquiring;

    [RelayCommand]
    private void OpenSettings()
    {
        _dialogService.ShowSettings(this);
    }

    [RelayCommand]
    private async Task SaveAndApplyConfigAsync()
    {
        if (!TryBuildSettings(out var settings, out var error))
        {
            _dialogService.ShowError("配置无效", error!);
            return;
        }

        await _repository.SaveSettingsAsync(settings);
        _savedSettings = settings.Clone();
        _acquisitionService.UpdateSettings(settings);
        UpdatePlotAxisTitles(settings);
        StatusMessage = $"配置已保存并应用 (采集间隔 {settings.SampleIntervalMs}ms)";
        AppendLog($"已保存PLC配置：IP={settings.IpAddress}:{settings.Port}, 间隔={settings.SampleIntervalMs}ms, 次数={settings.CycleCountAddress}, 触发={settings.TriggerAddress}, 距离={settings.DistanceAddress}, 压力={settings.PressureAddress}, 电压={settings.VoltageAddress}, 电流={settings.CurrentAddress}, 功率={settings.PowerAddress}, 电子秤={settings.ScaleAddress}, 起始位置={settings.StartPositionAddress}, 结束位置={settings.EndPositionAddress}。");
    }

    public void RestoreSavedSettings()
    {
        if (_savedSettings is not null)
        {
            ApplySettingsToViewModel(_savedSettings);
        }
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
        UseSimulator = true;
        if (!TryBuildSettings(out var settings, out var error))
        {
            _dialogService.ShowError("参数校验失败", error!);
            return;
        }

        try
        {
            if (AcquisitionState is AcquisitionState.Disconnected or AcquisitionState.Error)
            {
                await _repository.SaveSettingsAsync(settings);
                _savedSettings = settings.Clone();
                await _acquisitionService.ConnectAsync(settings);
                UpdatePlotAxisTitles(settings);
            }

            if (AcquisitionState == AcquisitionState.ConnectedIdle)
            {
                _acquisitionService.UpdateSettings(settings);
                _acquisitionService.StartMonitoring();
            }

            _acquisitionService.ResetSessionTracking();
            SimulatorCycleCount = 1;
            _acquisitionService.StartSimulatorAutoSweep(totalCycles: 3);
            StatusMessage = "正在执行 3 次自动仿真测试 (区间 20 < 距离 < 440)...";
            AppendLog("[自动仿真] 已启动 3 次往复采集演示：依次模拟次数=1→2→3，并在结束后自动保存数据。");
        }
        catch (Exception ex)
        {
            StatusMessage = $"自动仿真启动失败: {ex.Message}";
            _dialogService.ShowError("自动仿真失败", ex.Message);
        }
    }

    private bool CanRunAutoSimulation() =>
        AcquisitionState is AcquisitionState.Disconnected or AcquisitionState.Error ||
        (UseSimulator && AcquisitionState is AcquisitionState.ConnectedIdle or AcquisitionState.MonitoringTrigger);

    private bool CanUseSimulatorTrigger() =>
        UseSimulator && AcquisitionState is AcquisitionState.ConnectedIdle or AcquisitionState.MonitoringTrigger or AcquisitionState.Acquiring;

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
        CurrentSessionTitle = "已清空视图";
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
        StatusMessage = $"已加载历史记录: {session.SessionName} ({samples.Count} 点)";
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

            StatusMessage = $"已导出 {samples.Count} 条数据至 {filePath}";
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
        EndPositionAddress: EndPositionChannel.AddressText);

    private void OnAcquisitionStateChanged(object? sender, AcquisitionState state)
    {
        _dispatcher.Invoke(() =>
        {
            AcquisitionState = state;
        });
    }

    private void OnTriggerValueUpdated(object? sender, int value)
    {
        _dispatcher.Invoke(() =>
        {
            CurrentTriggerValue = value;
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
            TargetCycleCount = e.TargetCycleCount;
            CompletedCycleCount = 0;
            StatusMessage = $"检测到触发信号，开始第 {e.TargetCycleCount} 次采集";
        });

        QueuePersistence(() => HandleSessionStartedAsync(e));
    }

    private void OnSessionResumed(object? sender, AcquisitionSessionStartedEventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            CurrentCycleNumber = e.TargetCycleCount;
            TargetCycleCount = Math.Max(TargetCycleCount, e.TargetCycleCount);
            StatusMessage = $"继续叠加第 {e.TargetCycleCount} 次曲线";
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
                e.TargetCycleCount).ConfigureAwait(false);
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
            _dispatcher.Invoke(() => AppendLog($"创建测试会话记录失败: {ex.Message}"));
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
            _dispatcher.Invoke(() => AppendLog($"恢复测试会话记录失败: {ex.Message}"));
        }
    }

    private void OnCycleStarted(object? sender, AcquisitionCycleStartedEventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            CurrentCycleNumber = e.CycleNumber;
            TargetCycleCount = Math.Max(TargetCycleCount, e.CycleNumber);
            StatusMessage = $"正在采集第 {e.CycleNumber} 次曲线 (同图共 {Math.Max(ActiveCurveCount, 1)} 条)";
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
            CurrentCycleNumber = sample.CycleNumber;
            CollectedSampleCount = _activeSamples.Count;

            AddSampleToPlots(sample);
            ActiveCurveCount = _pressureSeriesByCycle.Count;
            StatusMessage = sample.IsInPositionRange
                ? $"正在采集第 {sample.CycleNumber} 次曲线 (同图共 {ActiveCurveCount} 条)"
                : $"第 {sample.CycleNumber} 次等待进入有效位置区间 ({sample.StartPosition} < {sample.Distance} < {sample.EndPosition})";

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
            _dispatcher.Invoke(() => AppendLog($"写入数据库异常: {ex.Message}"));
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
                StatusMessage = $"本轮采集已保存：共 {ActiveCurveCount} 条曲线，{e.SampleCount} 点（继续监听下次触发）";
                AppendLog(
                    $"采集暂停/结束并已保存：当前共 {e.CompletedCycleCount} 次（{e.SampleCount} 点）。若次数递增将继续同图叠加；若次数重置将开启新测试。");
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => AppendLog($"完成会话保存失败: {ex.Message}"));
        }
    }

    private void OnErrorOccurred(object? sender, string message)
    {
        _dispatcher.Invoke(() =>
        {
            StatusMessage = message;
            AppendLog(message);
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
        }).ConfigureAwait(false);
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

    private void ClearPlotData()
    {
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

        GetOrCreateCycleSeries(PressurePlotModel, _pressureSeriesByCycle, sample.CycleNumber)
            .Points.Add(new DataPoint(sample.Distance, sample.Pressure));
        GetOrCreateCycleSeries(VoltagePlotModel, _voltageSeriesByCycle, sample.CycleNumber)
            .Points.Add(new DataPoint(sample.Distance, sample.Voltage));
        GetOrCreateCycleSeries(CurrentPlotModel, _currentSeriesByCycle, sample.CycleNumber)
            .Points.Add(new DataPoint(sample.Distance, sample.Current));
        GetOrCreateCycleSeries(PowerPlotModel, _powerSeriesByCycle, sample.CycleNumber)
            .Points.Add(new DataPoint(sample.Distance, sample.Power));
    }

    private static LineSeries GetOrCreateCycleSeries(
        PlotModel model,
        IDictionary<int, LineSeries> seriesByCycle,
        int cycleNumber)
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
            CanTrackerInterpolatePoints = false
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

    private void InvalidateAllPlots()
    {
        PressurePlotModel.InvalidatePlot(true);
        VoltagePlotModel.InvalidatePlot(true);
        CurrentPlotModel.InvalidatePlot(true);
        PowerPlotModel.InvalidatePlot(true);
    }

    private void UpdatePlotAxisTitles(AcquisitionSettings settings)
    {
        SetAxesTitle(PressurePlotModel, $"距离 ({settings.DistanceAddress})", $"压力 ({settings.PressureAddress})");
        SetAxesTitle(VoltagePlotModel, $"距离 ({settings.DistanceAddress})", $"电压 ({settings.VoltageAddress})");
        SetAxesTitle(CurrentPlotModel, $"距离 ({settings.DistanceAddress})", $"电流 ({settings.CurrentAddress})");
        SetAxesTitle(PowerPlotModel, $"距离 ({settings.DistanceAddress})", $"功率 ({settings.PowerAddress})");
        InvalidateAllPlots();
    }

    private static void SetAxesTitle(PlotModel model, string xTitle, string yTitle)
    {
        if (model.Axes.Count >= 2)
        {
            model.Axes[0].Title = xTitle;
            model.Axes[1].Title = yTitle;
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
            TitleColor = OxyColor.Parse("#0F172A"),
            DefaultFont = "Microsoft YaHei",
            Background = OxyColors.White,
            PlotAreaBorderColor = OxyColor.Parse("#CBD5E1"),
            PlotAreaBorderThickness = new OxyThickness(1),
            IsLegendVisible = false
        };

        var xAxis = new LinearAxis
        {
            Position = AxisPosition.Bottom,
            Title = xTitle,
            TitleFontSize = 11,
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.Parse("#E2E8F0"),
            MinorGridlineStyle = LineStyle.Dot,
            MinorGridlineColor = OxyColor.Parse("#F1F5F9"),
            TextColor = OxyColor.Parse("#475569"),
            TitleColor = OxyColor.Parse("#334155")
        };

        var yAxis = new LinearAxis
        {
            Position = AxisPosition.Left,
            Title = yTitle,
            TitleFontSize = 11,
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.Parse("#E2E8F0"),
            MinorGridlineStyle = LineStyle.Dot,
            MinorGridlineColor = OxyColor.Parse("#F1F5F9"),
            TextColor = OxyColor.Parse("#475569"),
            TitleColor = OxyColor.Parse("#334155")
        };

        model.Axes.Add(xAxis);
        model.Axes.Add(yAxis);
        model.Legends.Add(new Legend
        {
            IsLegendVisible = false,
            LegendPlacement = LegendPlacement.Inside,
            LegendPosition = LegendPosition.RightTop,
            LegendOrientation = LegendOrientation.Vertical,
            LegendBackground = OxyColor.Parse("#F8FAFCE6"),
            LegendBorder = OxyColor.Parse("#CBD5E1"),
            LegendBorderThickness = 1,
            LegendFontSize = 9
        });
        return model;
    }

    private bool TryBuildSettings(out AcquisitionSettings settings, out string? error)
    {
        settings = new AcquisitionSettings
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
            UseSimulator = UseSimulator
        };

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

    private void ApplySettingsToViewModel(AcquisitionSettings s)
    {
        IpAddress = s.IpAddress;
        Port = s.Port;
        SlaveId = s.SlaveId;
        SelectedPlcSeries = s.PlcSeries;
        SelectedByteOrder = s.ByteOrder;
        SampleIntervalMs = s.SampleIntervalMs;
        UseSimulator = s.UseSimulator;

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
    }

    private void AppendLog(string message)
    {
        ActivityLogs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
        if (ActivityLogs.Count > 100)
        {
            ActivityLogs.RemoveAt(ActivityLogs.Count - 1);
        }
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
            _dispatcher.Invoke(() => AppendLog($"前一项数据保存异常: {ex.Message}"));
        }

        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => AppendLog($"数据持久化队列异常: {ex.Message}"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _acquisitionService.DisposeAsync();
        Task persistence;
        lock (_persistenceSync)
        {
            persistence = _persistenceTail;
        }
        await persistence.ConfigureAwait(false);
    }
}
