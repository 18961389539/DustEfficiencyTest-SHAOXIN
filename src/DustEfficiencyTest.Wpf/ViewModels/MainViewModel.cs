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
    [NotifyCanExecuteChangedFor(nameof(RunAutoSimulationCommand))]
    private bool _useSimulator;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SimTriggerOnCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimTriggerOffCommand))]
    [NotifyCanExecuteChangedFor(nameof(SimNextCycleCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunAutoSimulationCommand))]
    private AcquisitionState _acquisitionState = AcquisitionState.Disconnected;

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
    private string _statusMessage = "正在初始化并自动连接 PLC...";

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
        DustWeightChannel.SetPlcSeries(value);
        BinEmptyWeightChannel.SetPlcSeries(value);
        BinAfterWeightChannel.SetPlcSeries(value);
    }

    partial void OnDustWeightChanged(float value) => SyncSessionWeights();
    partial void OnBinEmptyWeightChanged(float value) => SyncSessionWeights();
    partial void OnBinAfterWeightChanged(float value) => SyncSessionWeights();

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
        if (_suppressSimulatorAutoSwitch || !_isInitialized || _isDisposed)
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
        AppendLog($"已保存PLC配置：IP={settings.IpAddress}:{settings.Port}, 间隔={settings.SampleIntervalMs}ms, 次数={settings.CycleCountAddress}, 触发={settings.TriggerAddress}, 距离={settings.DistanceAddress}, 压力={settings.PressureAddress}, 电压={settings.VoltageAddress}, 电流={settings.CurrentAddress}, 功率={settings.PowerAddress}, 电子秤={settings.ScaleAddress}, 起始位置={settings.StartPositionAddress}, 结束位置={settings.EndPositionAddress}。");
        await SwitchModeAndReconnectAsync(persistUseSimulator: false);
    }

    public void RestoreSavedSettings()
    {
        if (_savedSettings is not null)
        {
            var simulatorChanged = UseSimulator != _savedSettings.UseSimulator;
            ApplySettingsToViewModel(_savedSettings);
            if (simulatorChanged && _isInitialized && !_isDisposed)
            {
                _ = SwitchModeAndReconnectAsync(persistUseSimulator: false);
            }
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
            var needsConnect = !_acquisitionService.IsConnected ||
                               _acquisitionService.State is AcquisitionState.Disconnected or AcquisitionState.Error;

            if (needsConnect)
            {
                if (!TryBuildSettings(out var settings, out var validationError))
                {
                    _dispatcher.Invoke(() => StatusMessage = $"配置无效，暂停自动连接: {validationError}");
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
                            StatusMessage = settings.UseSimulator
                                ? "正在自动启动模拟PLC..."
                                : $"正在自动连接 PLC {settings.IpAddress}:{settings.Port} ...";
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
                            UpdatePlotAxisTitles(settings);
                            StatusMessage = $"已自动连接 {modeName}，正在监听触发 ({settings.TriggerAddress})";
                            AppendLog($"已自动连接 {modeName} 并自动开启监听 ({settings.TriggerAddress})。");
                        });
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _dispatcher.Invoke(() =>
                        {
                            AcquisitionState = AcquisitionState.Error;
                            StatusMessage = settings.UseSimulator
                                ? $"模拟PLC启动异常: {ex.Message}"
                                : $"等待 PLC {settings.IpAddress}:{settings.Port} 上线 (2秒后自动重连)...";

                            if (!string.Equals(lastLoggedError, ex.Message, StringComparison.Ordinal))
                            {
                                lastLoggedError = ex.Message;
                                AppendLog($"自动连接未就绪，将在后台自动重试: {ex.Message}");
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
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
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
                    StatusMessage = "正在执行 3 次自动仿真测试 (区间 20 < 距离 < 440)...";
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
            StatusMessage = $"自动仿真启动失败: {ex.Message}";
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
            val => DustWeight = val);
    }

    [RelayCommand]
    private async Task WeighBinEmptyAsync()
    {
        await CaptureWeightAsync(
            "尘桶净重称重",
            BinEmptyWeightChannel,
            val => BinEmptyWeight = val);
    }

    [RelayCommand]
    private async Task WeighBinAfterAsync()
    {
        await CaptureWeightAsync(
            "尘桶吸尘后称重",
            BinAfterWeightChannel,
            val => BinAfterWeight = val);
    }

    private async Task CaptureWeightAsync(
        string stepLabel,
        AddressChannelViewModel channel,
        Action<float> applyValue)
    {
        try
        {
            if (!channel.IsValid)
            {
                _dialogService.ShowError("称重地址无效", $"{stepLabel}配置的 PLC 地址无效: {channel.ValidationError}");
                return;
            }

            float weight;
            if (_acquisitionService.IsConnected)
            {
                weight = await _acquisitionService.ReadWeightChannelAsync(channel.AddressText, channel.DataType);
            }
            else if (string.IsNullOrWhiteSpace(channel.AddressText) && LatestScaleWeight > 0)
            {
                weight = (float)Math.Round(LatestScaleWeight, 2);
            }
            else
            {
                StatusMessage = $"PLC 尚未连接，请连接后称重或直接手动输入{stepLabel}";
                AppendLog($"[称重] {stepLabel}跳过自动读取：PLC 尚未连接。");
                return;
            }

            applyValue(weight);
            StatusMessage = $"{stepLabel}已记录: {weight:F2} g（有效灰尘 {EffectiveDustWeight:F2} g，吸尘率 {DustAbilityPercent:F2}%）";
            AppendLog($"[称重] {stepLabel}: {weight:F2} g");
        }
        catch (Exception ex)
        {
            StatusMessage = $"{stepLabel}读取失败: {ex.Message}";
            AppendLog($"[称重] {stepLabel}失败: {ex.Message}");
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
        EndPositionAddress: EndPositionChannel.AddressText,
        DustWeight: DustWeight,
        BinEmptyWeight: BinEmptyWeight,
        BinAfterWeight: BinAfterWeight);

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
        _suppressWeightPersistence = true;
        try
        {
            DustWeight = session.DustWeight;
            BinEmptyWeight = session.BinEmptyWeight;
            BinAfterWeight = session.BinAfterWeight;
        }
        finally
        {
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
            DustWeightAddress = DustWeightChannel.AddressText.Trim(),
            DustWeightDataType = DustWeightChannel.DataType,
            BinEmptyWeightAddress = BinEmptyWeightChannel.AddressText.Trim(),
            BinEmptyWeightDataType = BinEmptyWeightChannel.DataType,
            BinAfterWeightAddress = BinAfterWeightChannel.AddressText.Trim(),
            BinAfterWeightDataType = BinAfterWeightChannel.DataType,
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
