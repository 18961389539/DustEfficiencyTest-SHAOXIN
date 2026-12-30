using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Storage;

namespace DustEfficiencyTest.Core.Services;

public sealed class AcquisitionSessionStartedEventArgs : EventArgs
{
    public DateTime StartTime { get; init; }
    public AcquisitionSettings SettingsSnapshot { get; init; } = new();
    public int TargetCycleCount { get; init; }
}

public sealed class AcquisitionCycleStartedEventArgs : EventArgs
{
    public int CycleNumber { get; init; }
    public int TargetCycleCount { get; init; }
}

public sealed class AcquisitionCycleCompletedEventArgs : EventArgs
{
    public int CycleNumber { get; init; }
    public int TargetCycleCount { get; init; }
    public int SamplesInCycle { get; init; }
    public long TotalSampleCount { get; init; }
}

public sealed class AcquisitionSessionCompletedEventArgs : EventArgs
{
    public DateTime EndTime { get; init; }
    public long SampleCount { get; init; }
    public int CompletedCycleCount { get; init; }
    public int TargetCycleCount { get; init; }
    public bool TargetReached { get; init; }
}

public static class PlcReadbackChannelKeys
{
    public const string Trigger = "Trigger";
    public const string CycleCount = "CycleCount";
    public const string Distance = "Distance";
    public const string Pressure = "Pressure";
    public const string Voltage = "Voltage";
    public const string Current = "Current";
    public const string Power = "Power";
    public const string StartPosition = "StartPosition";
    public const string EndPosition = "EndPosition";
    public const string ForceDirection = "ForceDirection";
    public const string AshSpreadStart = "AshSpreadStart";
    public const string AshSpreadEnd = "AshSpreadEnd";
    public const string AshPressStart = "AshPressStart";
    public const string AshPressEnd = "AshPressEnd";
    public const string AshSpreadCount = "AshSpreadCount";
    public const string AshPressCount = "AshPressCount";
}

public sealed record PlcChannelReadback(
    double Value,
    string RawRegisters,
    bool IsCoil = false);

public sealed record PlcReadbackResult(
    int TriggerValue,
    int CycleCount,
    double Distance,
    float Pressure,
    float Voltage,
    float Current,
    float Power,
    double StartPosition,
    double EndPosition,
    IReadOnlyDictionary<string, PlcChannelReadback> ChannelReadbacks,
    ForceDirection ForceDirection = ForceDirection.Unknown);

/// <summary>
/// 每个轮询周期读取到的实时数值，无论当前是否处于采集周期内都会发布，
/// 供主页参数卡片实时刷新使用（不产生曲线采样点）。
/// </summary>
public sealed class LiveReadingsEventArgs : EventArgs
{
    public DateTime Timestamp { get; init; }
    public double Distance { get; init; }
    public float Pressure { get; init; }
    public float Voltage { get; init; }
    public float Current { get; init; }
    public float Power { get; init; }
    public double StartPosition { get; init; }
    public double EndPosition { get; init; }
    public ForceDirection ForceDirection { get; init; }
    public bool IsInPositionRange => PositionRangeFilter.IsValid(Distance, StartPosition, EndPosition);
}

public sealed class DataAcquisitionService : IAsyncDisposable
{
    private readonly Func<bool, IPlcClient> _clientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private IPlcClient? _activeClient;
    private volatile RuntimeConfig _runtime;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private PeriodicTimer? _timer;
    private readonly object _syncLock = new();
    private int _sessionGeneration;

    public AcquisitionState State { get; private set; } = AcquisitionState.Disconnected;
    public bool IsConnected => _activeClient?.IsConnected == true;
    public bool IsSimulatorActive => _activeClient is SimulatedPlcClient;

    /// <summary>采集质量诊断统计（轮询耗时分布、迟到 tick、重试/失败、丢轮、尖峰处理等）。</summary>
    public AcquisitionDiagnostics Diagnostics { get; } = new();

    /// <summary>
    /// 可选的电子秤重量来源：每个 20 ms 原始采样点在其采样时刻调用一次并随样本携带，
    /// 避免轮次发布（最多晚 1.3 秒）时再取“最新秤值”造成的时间错配。回调异常按 0 处理。
    /// </summary>
    public Func<float>? ScaleWeightProvider { get; set; }

    public event EventHandler<AcquisitionState>? StateChanged;
    public event EventHandler<int>? TriggerValueUpdated;
    public event EventHandler<LiveReadingsEventArgs>? LiveReadingsReceived;
    /// <summary>20 ms 采集/显示用采样流（仅用于界面实时曲线，不落库、不计入表格样本）。</summary>
    public event EventHandler<MeasurementSample>? DisplaySampleReceived;
    public event EventHandler<AcquisitionSessionStartedEventArgs>? SessionStarted;
    public event EventHandler<AcquisitionSessionStartedEventArgs>? SessionResumed;
    public event EventHandler<AcquisitionCycleStartedEventArgs>? CycleStarted;
    public event EventHandler<AcquisitionCycleCompletedEventArgs>? CycleCompleted;
    public event EventHandler<MeasurementSample>? SampleReceived;
    public event EventHandler<AcquisitionSessionCompletedEventArgs>? SessionCompleted;
    public event EventHandler<string>? ErrorOccurred;

    public DataAcquisitionService(Func<bool, IPlcClient> clientFactory)
        : this(clientFactory, TimeProvider.System)
    {
    }

    /// <summary>测试用：注入虚拟时间基准（采样计时、周期/轮次时间戳、超时等待均基于它）。</summary>
    public DataAcquisitionService(Func<bool, IPlcClient> clientFactory, TimeProvider timeProvider)
    {
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        var initialSettings = new AcquisitionSettings();
        _runtime = new RuntimeConfig(initialSettings, BuildChannelPlan(initialSettings));
    }

    public AcquisitionSettings CurrentSettings
    {
        get
        {
            lock (_syncLock)
            {
                return _runtime.Settings.Clone();
            }
        }
    }

    public void UpdateSettings(AcquisitionSettings newSettings)
    {
        ValidateSettings(newSettings);

        lock (_syncLock)
        {
            var snapshot = newSettings.Clone();
            _runtime = new RuntimeConfig(snapshot, BuildChannelPlan(snapshot));
            if (_activeClient is SimulatedPlcClient sim)
            {
                sim.UpdateSettings(snapshot);
            }
        }
    }

    public static void ValidateSettings(AcquisitionSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.IpAddress))
        {
            throw new ArgumentException("PLC IP地址不能为空。");
        }
        if (!IPAddress.TryParse(settings.IpAddress.Trim(), out _))
        {
            throw new ArgumentException("PLC IP地址格式无效。");
        }
        if (settings.Port is < (int)AcquisitionLimits.PortMin or > (int)AcquisitionLimits.PortMax)
        {
            throw new ArgumentException("PLC端口号必须在 1~65535 之间。");
        }
        if (settings.SlaveId is < (int)AcquisitionLimits.SlaveIdMin or > (int)AcquisitionLimits.SlaveIdMax)
        {
            throw new ArgumentException("PLC从站号必须在 1~247 之间。");
        }
        if (double.IsNaN(settings.PositionSpikeThresholdMm) ||
            settings.PositionSpikeThresholdMm < AcquisitionLimits.PositionSpikeThresholdMmMin ||
            settings.PositionSpikeThresholdMm > AcquisitionLimits.PositionSpikeThresholdMmMax)
        {
            throw new ArgumentException(
                $"位置尖峰阈值必须在 {AcquisitionLimits.PositionSpikeThresholdMmMin:0}～{AcquisitionLimits.PositionSpikeThresholdMmMax:0} mm 之间。");
        }

        var triggerMap = XinjeAddressConverter.Convert(settings.TriggerAddress, settings.PlcSeries);
        if (triggerMap.Area != ModbusRegisterArea.Coil)
        {
            EnsureIntegerDataType("触发值", settings.TriggerDataType);
            _ = XinjeAddressConverter.Convert(settings.TriggerAddress, settings.PlcSeries, settings.TriggerDataType);
        }

        EnsureIntegerDataType("采集次数", settings.CycleCountDataType);
        ValidateHoldingRegisterChannel("采集次数", settings.CycleCountAddress, settings.CycleCountDataType, settings.PlcSeries);
        EnsureIntegerDataType("距离", settings.DistanceDataType);
        ValidateHoldingRegisterChannel("距离", settings.DistanceAddress, settings.DistanceDataType, settings.PlcSeries);
        ValidateHoldingRegisterChannel("压力", settings.PressureAddress, settings.PressureDataType, settings.PlcSeries);
        ValidateHoldingRegisterChannel("电压", settings.VoltageAddress, settings.VoltageDataType, settings.PlcSeries);
        ValidateHoldingRegisterChannel("电流", settings.CurrentAddress, settings.CurrentDataType, settings.PlcSeries);
        ValidateHoldingRegisterChannel("功率", settings.PowerAddress, settings.PowerDataType, settings.PlcSeries);
        EnsureIntegerDataType("采集起始位置", settings.StartPositionDataType);
        ValidateHoldingRegisterChannel("采集起始位置", settings.StartPositionAddress, settings.StartPositionDataType, settings.PlcSeries);
        EnsureIntegerDataType("采集结束位置", settings.EndPositionDataType);
        ValidateHoldingRegisterChannel("采集结束位置", settings.EndPositionAddress, settings.EndPositionDataType, settings.PlcSeries);
        EnsureIntegerDataType("施力方向", settings.ForceDirectionDataType);
        ValidateHoldingRegisterChannel("施力方向", settings.ForceDirectionAddress, settings.ForceDirectionDataType, settings.PlcSeries);
        EnsureIntegerDataType("撒灰起点", settings.AshSpreadStartDataType);
        ValidateHoldingRegisterChannel("撒灰起点", settings.AshSpreadStartAddress, settings.AshSpreadStartDataType, settings.PlcSeries);
        EnsureIntegerDataType("撒灰终点", settings.AshSpreadEndDataType);
        ValidateHoldingRegisterChannel("撒灰终点", settings.AshSpreadEndAddress, settings.AshSpreadEndDataType, settings.PlcSeries);
        EnsureIntegerDataType("压灰起点", settings.AshPressStartDataType);
        ValidateHoldingRegisterChannel("压灰起点", settings.AshPressStartAddress, settings.AshPressStartDataType, settings.PlcSeries);
        EnsureIntegerDataType("压灰终点", settings.AshPressEndDataType);
        ValidateHoldingRegisterChannel("压灰终点", settings.AshPressEndAddress, settings.AshPressEndDataType, settings.PlcSeries);
        EnsureIntegerDataType("撒灰次数", settings.AshSpreadCountDataType);
        ValidateHoldingRegisterChannel("撒灰次数", settings.AshSpreadCountAddress, settings.AshSpreadCountDataType, settings.PlcSeries);
        EnsureIntegerDataType("压灰次数", settings.AshPressCountDataType);
        ValidateHoldingRegisterChannel("压灰次数", settings.AshPressCountAddress, settings.AshPressCountDataType, settings.PlcSeries);
        EnsurePositionDecimalPlaces("吸灰小数位", settings.PositionDecimalPlaces);
        EnsurePositionDecimalPlaces("撒灰小数位", settings.AshSpreadDecimalPlaces);
        EnsurePositionDecimalPlaces("压灰小数位", settings.AshPressDecimalPlaces);
        if (settings.BrushWidthMillimeters <= (float)AcquisitionLimits.BrushWidthMillimetersMin ||
            settings.BrushWidthMillimeters > (float)AcquisitionLimits.BrushWidthMillimetersMax)
        {
            throw new ArgumentException(
                $"地刷宽度必须大于 {AcquisitionLimits.BrushWidthMillimetersMin:0} mm 且不超过 {AcquisitionLimits.BrushWidthMillimetersMax:0} mm。");
        }
        if (settings.CreviceLengthMeters <= (float)AcquisitionLimits.CreviceLengthMetersMin ||
            settings.CreviceLengthMeters > (float)AcquisitionLimits.CreviceLengthMetersMax)
        {
            throw new ArgumentException(
                $"地板缝长度必须大于 {AcquisitionLimits.CreviceLengthMetersMin:0} m 且不超过 {AcquisitionLimits.CreviceLengthMetersMax:0} m。");
        }
        if (settings.ScaleBaudRate < AcquisitionLimits.ScaleBaudRateMin ||
            settings.ScaleBaudRate > AcquisitionLimits.ScaleBaudRateMax)
        {
            throw new ArgumentException(
                $"电子秤波特率必须在 {AcquisitionLimits.ScaleBaudRateMin:0}～{AcquisitionLimits.ScaleBaudRateMax:0} 之间。");
        }
        if (settings.ScaleCaptureMilliseconds < AcquisitionLimits.ScaleCaptureMillisecondsMin ||
            settings.ScaleCaptureMilliseconds > AcquisitionLimits.ScaleCaptureMillisecondsMax)
        {
            throw new ArgumentException(
                $"电子秤采集等待时间必须在 {AcquisitionLimits.ScaleCaptureMillisecondsMin:0}～{AcquisitionLimits.ScaleCaptureMillisecondsMax:0} ms 之间。");
        }
        if (string.IsNullOrWhiteSpace(settings.ReportOutputDirectory))
        {
            throw new ArgumentException("报表输出目录不能为空。");
        }
        if (string.IsNullOrWhiteSpace(settings.ReportTemplateFileName))
        {
            throw new ArgumentException("报表模板文件名不能为空。");
        }
    }

    private static void ValidateHoldingRegisterChannel(string name, string address, PlcDataType dataType, XinjePlcSeries series)
    {
        var map = XinjeAddressConverter.Convert(address, series, dataType);
        if (map.Area != ModbusRegisterArea.HoldingRegister)
        {
            throw new ArgumentException($"{name}地址({address})必须是寄存器地址(如 D500、HD0)。");
        }
    }

    private static void EnsureIntegerDataType(string channelName, PlcDataType dataType)
    {
        if (!IsIntegerDataType(dataType))
        {
            throw new ArgumentException(
                $"{channelName}的数据类型必须为整数类型（Int16/UInt16/Int32/UInt32），当前为 {dataType}。");
        }
    }

    private static bool IsIntegerDataType(PlcDataType dataType) =>
        dataType is PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int32 or PlcDataType.UInt32;

    private static void EnsurePositionDecimalPlaces(string name, int decimalPlaces)
    {
        if (decimalPlaces is < AcquisitionLimits.PositionDecimalPlacesMin or > AcquisitionLimits.PositionDecimalPlacesMax)
        {
            throw new ArgumentException(
                $"{name}必须在 {AcquisitionLimits.PositionDecimalPlacesMin}～{AcquisitionLimits.PositionDecimalPlacesMax} 之间。");
        }
    }

    public async Task ConnectAsync(AcquisitionSettings settings, CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UpdateSettings(settings);
            await DisconnectCoreAsync().ConfigureAwait(false);

            var client = CreateClient(settings);
            await client.ConnectAsync(settings.IpAddress, settings.Port, cancellationToken).ConfigureAwait(false);
            _activeClient = client;
            SetState(AcquisitionState.ConnectedIdle);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task DisconnectCoreAsync()
    {
        await StopMonitoringCoreAsync().ConfigureAwait(false);

        var client = _activeClient;
        _activeClient = null;
        if (client is not null)
        {
            try
            {
                await client.DisconnectAsync().ConfigureAwait(false);
            }
            finally
            {
                if (client is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        SetState(AcquisitionState.Disconnected);
    }

    /// <summary>开始监听采集。与 Connect/Disconnect/StopMonitoring 通过生命周期锁串行化，避免并发启停竞态。</summary>
    public void StartMonitoring()
    {
        _lifecycleLock.Wait();
        try
        {
            if (_activeClient is null || !_activeClient.IsConnected)
            {
                throw new InvalidOperationException("请先连接PLC后再开始监听采集。");
            }

            if (_loopTask is { IsCompleted: false })
            {
                return;
            }

            _timer?.Dispose();
            _loopCts?.Dispose();
            _loopTask = null;

            var settings = CurrentSettings;
            ValidateSettings(settings);

            Diagnostics.Reset();
            var cts = new CancellationTokenSource();
            var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(FixedSampleIntervalMs), _timeProvider);
            _loopCts = cts;
            _timer = timer;
            SetState(AcquisitionState.MonitoringTrigger);
            _loopTask = Task.Run(() => RunPollingLoopAsync(timer, cts.Token));
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopMonitoringAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopMonitoringCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopMonitoringCoreAsync()
    {
        var cts = _loopCts;
        var task = _loopTask;
        _loopCts = null;
        _loopTask = null;

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppFileLog.Error("ACQ", "轮询循环异常结束", ex);
            }
        }

        cts?.Dispose();
        _timer?.Dispose();
        _timer = null;

        if (_activeClient?.IsConnected == true)
        {
            SetState(AcquisitionState.ConnectedIdle);
        }
    }

    public void SetSimulatorTrigger(ushort value)
    {
        if (_activeClient is SimulatedPlcClient sim)
        {
            sim.SetTrigger(value);
        }
    }

    public void SetSimulatorCycleCount(int cycleCount)
    {
        if (_activeClient is SimulatedPlcClient sim)
        {
            sim.SetCycleCount(cycleCount);
        }
    }

    public void StartSimulatorAutoSweep(int totalCycles = 3)
    {
        if (_activeClient is SimulatedPlcClient sim)
        {
            sim.StartAutoSweep(totalCycles);
        }
    }

    public async Task TestConnectionAsync(
        AcquisitionSettings settings,
        CancellationToken cancellationToken = default)
    {
        ValidateSettings(settings);
        await using var client = CreateClient(settings);
        await client.ConnectAsync(settings.IpAddress, settings.Port, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlcReadbackResult> TestReadOnceAsync(
        AcquisitionSettings settings,
        CancellationToken cancellationToken = default)
    {
        ValidateSettings(settings);
        await using var client = CreateClient(settings);
        await client.ConnectAsync(settings.IpAddress, settings.Port, cancellationToken).ConfigureAwait(false);

        var channelReadbacks = new Dictionary<string, PlcChannelReadback>(StringComparer.Ordinal);
        var snapshot = await ReadAllChannelsAsync(client, settings, BuildChannelPlan(settings), cancellationToken, channelReadbacks).ConfigureAwait(false);
        await ReadProgramChannelReadbacksAsync(client, settings, channelReadbacks, cancellationToken).ConfigureAwait(false);
        var reading = snapshot.Reading;
        return new PlcReadbackResult(
            snapshot.TriggerValue,
            Math.Max(1, reading.RawCycleCount),
            reading.Distance,
            reading.Pressure,
            reading.Voltage,
            reading.Current,
            reading.Power,
            reading.StartPosition,
            reading.EndPosition,
            channelReadbacks,
            reading.ForceDirection);
    }

    public async Task<PlcChannelReadback> TestReadChannelAsync(
        AcquisitionSettings settings,
        string channelKey,
        CancellationToken cancellationToken = default)
    {
        (string Address, PlcDataType DataType)? holdingSpec = null;
        if (channelKey != PlcReadbackChannelKeys.Trigger)
        {
            holdingSpec = channelKey switch
            {
                PlcReadbackChannelKeys.CycleCount => (settings.CycleCountAddress, settings.CycleCountDataType),
                PlcReadbackChannelKeys.Distance => (settings.DistanceAddress, settings.DistanceDataType),
                PlcReadbackChannelKeys.Pressure => (settings.PressureAddress, settings.PressureDataType),
                PlcReadbackChannelKeys.Voltage => (settings.VoltageAddress, settings.VoltageDataType),
                PlcReadbackChannelKeys.Current => (settings.CurrentAddress, settings.CurrentDataType),
                PlcReadbackChannelKeys.Power => (settings.PowerAddress, settings.PowerDataType),
                PlcReadbackChannelKeys.StartPosition => (settings.StartPositionAddress, settings.StartPositionDataType),
                PlcReadbackChannelKeys.EndPosition => (settings.EndPositionAddress, settings.EndPositionDataType),
                PlcReadbackChannelKeys.ForceDirection => (settings.ForceDirectionAddress, settings.ForceDirectionDataType),
                PlcReadbackChannelKeys.AshSpreadStart => (settings.AshSpreadStartAddress, settings.AshSpreadStartDataType),
                PlcReadbackChannelKeys.AshSpreadEnd => (settings.AshSpreadEndAddress, settings.AshSpreadEndDataType),
                PlcReadbackChannelKeys.AshPressStart => (settings.AshPressStartAddress, settings.AshPressStartDataType),
                PlcReadbackChannelKeys.AshPressEnd => (settings.AshPressEndAddress, settings.AshPressEndDataType),
                PlcReadbackChannelKeys.AshSpreadCount => (settings.AshSpreadCountAddress, settings.AshSpreadCountDataType),
                PlcReadbackChannelKeys.AshPressCount => (settings.AshPressCountAddress, settings.AshPressCountDataType),
                _ => throw new ArgumentOutOfRangeException(nameof(channelKey), channelKey, "未知的采集通道键。")
            };
        }

        ValidateSettings(settings);
        await using var client = CreateClient(settings);
        await client.ConnectAsync(settings.IpAddress, settings.Port, cancellationToken).ConfigureAwait(false);

        if (channelKey == PlcReadbackChannelKeys.Trigger)
        {
            var triggerCaptured = new Dictionary<string, PlcChannelReadback>(StringComparer.Ordinal);
            _ = await ReadTriggerAsync(client, settings, cancellationToken, triggerCaptured).ConfigureAwait(false);
            return triggerCaptured[PlcReadbackChannelKeys.Trigger];
        }

        var spec = holdingSpec!.Value;
        var map = XinjeAddressConverter.Convert(spec.Address, settings.PlcSeries, spec.DataType);
        var count = XinjeAddressConverter.GetRegisterCount(spec.DataType);
        var regs = await client.ReadHoldingRegistersAsync(
            settings.SlaveId,
            map.ModbusAddress,
            count,
            cancellationToken).ConfigureAwait(false);
        var value = RegisterValueDecoder.DecodeAsDouble(regs, spec.DataType, settings.ByteOrder);
        return new PlcChannelReadback(value, FormatRegisterWords(regs));
    }

    /// <summary>
    /// 读取报表「程序信息」所需的撒灰、压灰起止位置（按各自小数位缩放为工程值 mm）
    /// 与各自的次数（独立地址，非负整数）。
    /// 仅在新测试会话开始时调用一次，不加入高频轮询批次。
    /// </summary>
    public async Task<ProgramInfoPositions> ReadProgramPositionsAsync(
        AcquisitionSettings settings,
        CancellationToken cancellationToken = default)
    {
        ValidateSettings(settings);
        // 优先复用当前已连接的活动客户端：会话开始时不再向 PLC 额外建立第二条 TCP 连接，
        // 规避部分 PLC 并发连接数受限导致新连接被拒或挤掉正在轮询的连接。
        var active = _activeClient;
        var client = active is { IsConnected: true } ? active : CreateClient(settings);
        // 共享/借用的客户端不能在这里连接或释放，否则会中断采集；仅自建客户端由本方法负责连接与释放。
        var ownsClient = !ReferenceEquals(client, active);
        if (ownsClient)
        {
            await client.ConnectAsync(settings.IpAddress, settings.Port, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var raw = new Dictionary<string, PlcChannelReadback>(StringComparer.Ordinal);
            await ReadProgramChannelReadbacksAsync(client, settings, raw, cancellationToken).ConfigureAwait(false);

            return new ProgramInfoPositions(
                AshSpreadStart: PositionValueFormat.FromRaw(raw[PlcReadbackChannelKeys.AshSpreadStart].Value, settings.AshSpreadDecimalPlaces),
                AshSpreadEnd: PositionValueFormat.FromRaw(raw[PlcReadbackChannelKeys.AshSpreadEnd].Value, settings.AshSpreadDecimalPlaces),
                AshPressStart: PositionValueFormat.FromRaw(raw[PlcReadbackChannelKeys.AshPressStart].Value, settings.AshPressDecimalPlaces),
                AshPressEnd: PositionValueFormat.FromRaw(raw[PlcReadbackChannelKeys.AshPressEnd].Value, settings.AshPressDecimalPlaces),
                AshSpreadCount: DecodeProgramCount(raw[PlcReadbackChannelKeys.AshSpreadCount].Value, "撒灰次数", settings.AshSpreadCountAddress),
                AshPressCount: DecodeProgramCount(raw[PlcReadbackChannelKeys.AshPressCount].Value, "压灰次数", settings.AshPressCountAddress));
        }
        finally
        {
            if (ownsClient)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static int DecodeProgramCount(double rawValue, string label, string address)
    {
        if (!double.IsFinite(rawValue) || rawValue < 0 || rawValue > int.MaxValue ||
            Math.Abs(rawValue - Math.Round(rawValue)) > double.Epsilon)
        {
            throw new InvalidOperationException($"{label}地址 {address} 必须返回非负整数，当前读取值为 {rawValue}。");
        }

        return (int)Math.Round(rawValue);
    }

    private static async Task ReadProgramChannelReadbacksAsync(
        IPlcClient client,
        AcquisitionSettings settings,
        IDictionary<string, PlcChannelReadback> captured,
        CancellationToken cancellationToken)
    {
        var specs = new (string Key, string Address, PlcDataType DataType)[]
        {
            (PlcReadbackChannelKeys.AshSpreadStart, settings.AshSpreadStartAddress, settings.AshSpreadStartDataType),
            (PlcReadbackChannelKeys.AshSpreadEnd, settings.AshSpreadEndAddress, settings.AshSpreadEndDataType),
            (PlcReadbackChannelKeys.AshPressStart, settings.AshPressStartAddress, settings.AshPressStartDataType),
            (PlcReadbackChannelKeys.AshPressEnd, settings.AshPressEndAddress, settings.AshPressEndDataType),
            (PlcReadbackChannelKeys.AshSpreadCount, settings.AshSpreadCountAddress, settings.AshSpreadCountDataType),
            (PlcReadbackChannelKeys.AshPressCount, settings.AshPressCountAddress, settings.AshPressCountDataType)
        };

        foreach (var (key, address, dataType) in specs)
        {
            var map = XinjeAddressConverter.Convert(address, settings.PlcSeries, dataType);
            var count = XinjeAddressConverter.GetRegisterCount(dataType);
            var regs = await client.ReadHoldingRegistersAsync(
                settings.SlaveId,
                map.ModbusAddress,
                count,
                cancellationToken).ConfigureAwait(false);
            var value = RegisterValueDecoder.DecodeAsDouble(regs, dataType, settings.ByteOrder);
            captured[key] = new PlcChannelReadback(value, FormatRegisterWords(regs));
        }
    }

    public void ResetSessionTracking()
    {
        Interlocked.Increment(ref _sessionGeneration);
    }

    /// <summary>
    /// 20 ms 轮询主循环：读取 → 诊断 → 状态机（会话/周期切换）→ 轮次网格缓冲/发布。
    /// 单拍偶然的解码/校验错误只跳过该拍；瞬时通讯失败在本拍内重试，连续失败达到阈值才升级为 Error。
    /// </summary>
    private async Task RunPollingLoopAsync(PeriodicTimer timer, CancellationToken ct)
    {
        var timeProvider = _timeProvider;
        var state = new AcquisitionSessionStateMachine(timeProvider, Volatile.Read(ref _sessionGeneration));
        var grid = new RoundGridBuffer();
        var consecutiveFailures = 0;
        long lastPollStartedTimestamp = 0;
        var hasLastPoll = false;
        long sessionStartTimestamp = 0;
        long cycleStartTimestamp = 0;
        var positionGate = new PositionTimingGate();
        var positionTimingActive = false;
        var positionTimingConfigured = false;
        double segmentStartElapsedMs = 0d;
        DateTime sessionStartLocal = default;
        long lastSlowPollLogTimestamp = 0;

        void EmitPendingSamples(bool allowPartial, RoundSample? nextBracket)
        {
            if (grid.PendingCount == 0)
            {
                return;
            }

            var assembly = grid.BuildGrid(allowPartial, _runtime.Settings.PositionSpikeThresholdMm, nextBracket);
            if (assembly.RoundDroppedForMissingLeftNeighbor)
            {
                Diagnostics.RecordRoundDropped();
                AppFileLog.Warning("ACQ",
                    $"轮次丢弃(轮首缺左邻点): cycle={state.CurrentCycleNumber}, roundIndex={grid.CurrentRoundIndex}, pending={grid.PendingCount}, " +
                    $"firstRoundMs={assembly.FirstRawRoundElapsedMs:F0}, lastRoundMs={assembly.LastRawRoundElapsedMs:F0}");
                grid.ClearPending();
                return;
            }

            if (assembly.SpikesRepaired > 0 || assembly.SlotsDropped > 0)
            {
                Diagnostics.RecordSpikesRepaired(assembly.SpikesRepaired);
                Diagnostics.RecordSpikesDropped(assembly.SlotsDropped);
                AppFileLog.Warning("ACQ",
                    $"孤立位置尖峰处理: cycle={state.CurrentCycleNumber}, roundIndex={grid.CurrentRoundIndex}, " +
                    $"重插值={assembly.SpikesRepaired}, 剔除首尾={assembly.SlotsDropped}, 网格点={assembly.SlotsBuilt}->{assembly.Samples.Count}");
            }

            foreach (var sample in assembly.Samples)
            {
                state.RegisterEmittedSample();
                InvokeSubscribersSafely(
                    SampleReceived,
                    this,
                    sample with { SampleIndex = state.TotalSampleCount },
                    nameof(SampleReceived));
            }

            grid.ClearPending();
        }

        void ExecuteActions(IReadOnlyList<AcquisitionAction> actions)
        {
            foreach (var action in actions)
            {
                switch (action)
                {
                    case SessionStartedAction started:
                        // 计时起点取事件处理开始前的实际时刻（与旧实现“重启秒表后再发事件”一致）：
                        // 会话开始/周期开始订阅者（UI 清曲线、落库排队等）耗时不能吃掉本轮的采样时间窗。
                        sessionStartTimestamp = timeProvider.GetTimestamp();
                        sessionStartLocal = started.StartTime;
                        InvokeSubscribersSafely(
                            SessionStarted,
                            this,
                            new AcquisitionSessionStartedEventArgs
                            {
                                StartTime = started.StartTime,
                                SettingsSnapshot = started.SettingsSnapshot,
                                TargetCycleCount = started.TargetCycleCount
                            },
                            nameof(SessionStarted));
                        AppFileLog.Info("ACQ", $"会话开始: cycle={started.TargetCycleCount}");
                        break;

                    case SessionResumedAction resumed:
                        InvokeSubscribersSafely(
                            SessionResumed,
                            this,
                            new AcquisitionSessionStartedEventArgs
                            {
                                StartTime = resumed.StartTime,
                                SettingsSnapshot = resumed.SettingsSnapshot,
                                TargetCycleCount = resumed.TargetCycleCount
                            },
                            nameof(SessionResumed));
                        AppFileLog.Info("ACQ", $"会话续测: cycle={resumed.TargetCycleCount}");
                        break;

                    case CycleStartedAction cycleStarted:
                        cycleStartTimestamp = timeProvider.GetTimestamp();
                        positionGate.Reset();
                        positionTimingActive = false;
                        positionTimingConfigured = false;
                        grid.Reset();
                        if (State != AcquisitionState.Acquiring)
                        {
                            SetState(AcquisitionState.Acquiring);
                        }

                        InvokeSubscribersSafely(
                            CycleStarted,
                            this,
                            new AcquisitionCycleStartedEventArgs
                            {
                                CycleNumber = cycleStarted.CycleNumber,
                                TargetCycleCount = cycleStarted.TargetCycleCount
                            },
                            nameof(CycleStarted));
                        break;

                    case CycleCompletedAction cycleCompleted:
                        InvokeSubscribersSafely(
                            CycleCompleted,
                            this,
                            new AcquisitionCycleCompletedEventArgs
                            {
                                CycleNumber = cycleCompleted.CycleNumber,
                                TargetCycleCount = cycleCompleted.TargetCycleCount,
                                SamplesInCycle = cycleCompleted.SamplesInCycle,
                                TotalSampleCount = cycleCompleted.TotalSampleCount
                            },
                            nameof(CycleCompleted));
                        break;

                    case SessionCompletedAction sessionCompleted:
                        InvokeSubscribersSafely(
                            SessionCompleted,
                            this,
                            new AcquisitionSessionCompletedEventArgs
                            {
                                EndTime = sessionCompleted.EndTime,
                                SampleCount = sessionCompleted.SampleCount,
                                CompletedCycleCount = sessionCompleted.CompletedCycleCount,
                                TargetCycleCount = sessionCompleted.TargetCycleCount,
                                TargetReached = sessionCompleted.TargetReached
                            },
                            nameof(SessionCompleted));
                        break;
                }
            }
        }

        float ReadScaleWeight()
        {
            var provider = ScaleWeightProvider;
            if (provider is null)
            {
                return 0f;
            }

            try
            {
                return provider();
            }
            catch (Exception ex)
            {
                AppFileLog.Warning("ACQ", $"读取电子秤重量失败，已按 0 处理: {ex.GetType().Name}: {ex.Message}");
                return 0f;
            }
        }

        try
        {
            while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // 以本拍开始时刻作为样本时间基准（而非读取完成后的时刻），
                // 使采样节拍与 PLC 读取耗时解耦，避免单次读取延迟把整条时间轴向后拖。
                var tickStartedTimestamp = timeProvider.GetTimestamp();
                var client = _activeClient;
                if (client is null || !client.IsConnected)
                {
                    SetState(AcquisitionState.Disconnected);
                    break;
                }

                var runtime = _runtime;
                var cfg = runtime.Settings;
                var plan = runtime.Plan;
                var scaleWeight = ReadScaleWeight();

                try
                {
                    var snapshot = await ReadSnapshotWithRetryAsync(client, cfg, plan, ct).ConfigureAwait(false);
                    var finishedTimestamp = timeProvider.GetTimestamp();
                    var pollElapsedMs = timeProvider.GetElapsedTime(tickStartedTimestamp, finishedTimestamp).TotalMilliseconds;
                    var intervalMs = hasLastPoll
                        ? timeProvider.GetElapsedTime(lastPollStartedTimestamp, tickStartedTimestamp).TotalMilliseconds
                        : 0d;
                    lastPollStartedTimestamp = tickStartedTimestamp;
                    hasLastPoll = true;
                    Diagnostics.RecordPoll(pollElapsedMs, intervalMs, late: pollElapsedMs > FixedSampleIntervalMs);
                    consecutiveFailures = 0;

                    if (pollElapsedMs > SlowPollWarningMilliseconds &&
                        (lastSlowPollLogTimestamp == 0 ||
                         timeProvider.GetElapsedTime(lastSlowPollLogTimestamp, finishedTimestamp).TotalSeconds >= 1d))
                    {
                        lastSlowPollLogTimestamp = finishedTimestamp;
                        AppFileLog.Warning("ACQ",
                            $"轮询耗时异常: {pollElapsedMs:F0}ms（p95 {Diagnostics.Snapshot().PollDurationP95Ms:F1}ms）, " +
                            $"cycle={state.CurrentCycleNumber}, trigger={snapshot.TriggerValue}, rawCycle={snapshot.Reading.RawCycleCount}, distance={snapshot.Reading.Distance:F2}");
                    }

                    var triggerValue = snapshot.TriggerValue;
                    var reading = snapshot.Reading;
                    var localNow = timeProvider.GetLocalNow().DateTime;

                    InvokeSubscribersSafely(TriggerValueUpdated, this, triggerValue, nameof(TriggerValueUpdated));
                    InvokeSubscribersSafely(
                        LiveReadingsReceived,
                        this,
                        new LiveReadingsEventArgs
                        {
                            Timestamp = localNow,
                            Distance = reading.Distance,
                            Pressure = reading.Pressure,
                            Voltage = reading.Voltage,
                            Current = reading.Current,
                            Power = reading.Power,
                            StartPosition = reading.StartPosition,
                            EndPosition = reading.EndPosition,
                            ForceDirection = reading.ForceDirection
                        },
                        nameof(LiveReadingsReceived));

                    // 状态机内部会更新周期号/计数，切换日志先快照切换前的旧值。
                    var cycleBeforeProcess = state.CurrentCycleNumber;
                    var lastEffectiveCycleBefore = state.LastEffectiveCycle;
                    var samplesInCycleBefore = state.SamplesInCycle;
                    var totalSamplesBefore = state.TotalSampleCount;

                    var decision = state.Process(
                        triggerValue,
                        reading.RawCycleCount,
                        cfg,
                        Volatile.Read(ref _sessionGeneration),
                        flushPending: () => EmitPendingSamples(allowPartial: true, nextBracket: null));

                    // 状态切换前的日志：记录切换发生前（旧周期）的计数与上下文。
                    switch (decision.Transition)
                    {
                        case TickTransitionKind.TriggerStop:
                            AppFileLog.Info("ACQ",
                                $"触发结束: cycle={cycleBeforeProcess}, samplesInCycle={samplesInCycleBefore}, " +
                                $"totalSamples={totalSamplesBefore}, pending={grid.PendingCount}");
                            break;
                        case TickTransitionKind.CycleReset:
                            AppFileLog.Warning("ACQ",
                                $"周期回退/归零切换: oldCycle={cycleBeforeProcess}, newCycle={(reading.RawCycleCount <= 0 ? 1 : reading.RawCycleCount)}, rawCycle={reading.RawCycleCount}");
                            break;
                        case TickTransitionKind.CycleIncremented:
                            AppFileLog.Info("ACQ",
                                $"周期递增: {lastEffectiveCycleBefore}->{reading.RawCycleCount}, " +
                                $"cycleElapsedMs={timeProvider.GetElapsedTime(cycleStartTimestamp, tickStartedTimestamp).TotalMilliseconds:F0}, roundIndex={grid.CurrentRoundIndex}");
                            break;
                    }

                    ExecuteActions(decision.Actions);

                    if (decision.Transition == TickTransitionKind.TriggerStart)
                    {
                        AppFileLog.Info("ACQ",
                            $"触发开始(上升沿): cycle={state.CurrentCycleNumber}, trigger={triggerValue}, rawCycle={reading.RawCycleCount}, " +
                            $"distance={reading.Distance:F2}, forceDir={reading.ForceDirection}");
                    }
                    else if (decision.Transition == TickTransitionKind.TriggerStop)
                    {
                        SetState(AcquisitionState.MonitoringTrigger);
                    }

                    if (decision.SkipSampleThisTick || !state.CycleActive)
                    {
                        continue;
                    }

                    var sessionElapsedMs = Math.Round(
                        timeProvider.GetElapsedTime(sessionStartTimestamp, tickStartedTimestamp).TotalMilliseconds, 1);
                    var timingTransition = positionGate.Process(
                        reading.Distance, reading.StartPosition, reading.EndPosition, sessionElapsedMs);
                    switch (timingTransition)
                    {
                        case PositionTimingTransition.Started:
                            segmentStartElapsedMs = positionGate.SegmentStartElapsedMs;
                            positionTimingActive = true;
                            positionTimingConfigured = true;
                            EmitPendingSamples(allowPartial: true, nextBracket: null);
                            grid.Reset();
                            AppFileLog.Info("ACQ",
                                $"单程计时开始: cycle={state.CurrentCycleNumber}, segment={positionGate.SegmentNumber}, " +
                                $"distance={reading.Distance:F2}, range={reading.StartPosition:F2}~{reading.EndPosition:F2}, " +
                                $"startMs={segmentStartElapsedMs:F1}");
                            break;
                        case PositionTimingTransition.Stopped:
                            positionTimingActive = false;
                            EmitPendingSamples(allowPartial: true, nextBracket: null);
                            grid.Reset();
                            AppFileLog.Info("ACQ",
                                $"单程计时结束: cycle={state.CurrentCycleNumber}, segment={positionGate.SegmentNumber}, " +
                                $"distance={reading.Distance:F2}, range={reading.StartPosition:F2}~{reading.EndPosition:F2}");
                            break;
                        case PositionTimingTransition.Disabled:
                            if (positionTimingConfigured)
                            {
                                positionTimingActive = false;
                                positionTimingConfigured = false;
                                EmitPendingSamples(allowPartial: true, nextBracket: null);
                                grid.Reset();
                            }
                            break;
                    }

                    // 有效区间内按单程起点计时；区间未配置时退回按触发信号起始的周期计时。
                    var cycleElapsedMs = positionTimingActive
                        ? Math.Max(0d, sessionElapsedMs - segmentStartElapsedMs)
                        : timeProvider.GetElapsedTime(cycleStartTimestamp, tickStartedTimestamp).TotalMilliseconds;
                    var roundIndex = (int)Math.Floor(cycleElapsedMs / FixedRoundDurationMs);
                    var roundElapsedMs = cycleElapsedMs - roundIndex * FixedRoundDurationMs;
                    var sampleElapsedMs = Math.Round(sessionElapsedMs, 1);

                    var sample = new MeasurementSample(
                        SampleIndex: 0,
                        Timestamp: sessionStartLocal.AddMilliseconds(sampleElapsedMs),
                        ElapsedMs: sampleElapsedMs,
                        TriggerValue: triggerValue,
                        Distance: reading.Distance,
                        Pressure: reading.Pressure,
                        Voltage: reading.Voltage,
                        Current: reading.Current,
                        Power: reading.Power,
                        CycleNumber: state.CurrentCycleNumber,
                        CycleElapsedMs: Math.Round(cycleElapsedMs, 1),
                        ScaleWeight: scaleWeight,
                        StartPosition: reading.StartPosition,
                        EndPosition: reading.EndPosition,
                        ForceDirection: reading.ForceDirection);

                    // 位置计时生效时仅缓存区间内采样；区间未配置则退回触发计时，全部采样照常缓存。
                    if (positionTimingActive || timingTransition == PositionTimingTransition.Disabled)
                    {
                        if (roundIndex > grid.CurrentRoundIndex)
                        {
                            var roundDelta = roundIndex - grid.CurrentRoundIndex;
                            var bracketElapsedMs = roundElapsedMs + roundDelta * FixedRoundDurationMs;
                            if (roundDelta > 1)
                            {
                                AppFileLog.Warning("ACQ",
                                    $"轮次跳变: cycle={state.CurrentCycleNumber}, round {grid.CurrentRoundIndex}->{roundIndex}, delta={roundDelta}, roundElapsedMs={roundElapsedMs:F0}");
                            }

                            // 以本拍（下一轮首个 20 ms 点，时间折算到上一轮）作为 1300 ms 网格点的右邻点提交上一轮。
                            EmitPendingSamples(allowPartial: false, new RoundSample(sample, bracketElapsedMs));
                            grid.SetRoundIndex(roundIndex);
                        }

                        // 只有位置落在有效区间内时才进入本轮缓冲（供 100 ms 网格插值写入表格/落库）。
                        grid.Add(new RoundSample(sample, roundElapsedMs));
                    }

                    InvokeSubscribersSafely(DisplaySampleReceived, this, sample, nameof(DisplaySampleReceived));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (PlcDataValidationException ex)
                {
                    // 单拍数据校验失败（如周期号读到非法值）：只跳过本拍，不判定为断线、不终止整轮采集。
                    Diagnostics.RecordDecodeError();
                    AppFileLog.Warning("ACQ", $"轮询数据校验异常，已跳过本拍: cycle={state.CurrentCycleNumber}, {ex.Message}");
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    Diagnostics.RecordPollFailure();
                    if (consecutiveFailures >= MaxConsecutivePollFailures)
                    {
                        AppFileLog.Error("ACQ", $"通讯连续失败 {consecutiveFailures} 次: cycle={state.CurrentCycleNumber}, state={State}", ex);
                        SetState(AcquisitionState.Error);
                        InvokeSubscribersSafely(ErrorOccurred, this, $"通讯读取异常: {ex.Message}", nameof(ErrorOccurred));
                        break;
                    }

                    AppFileLog.Warning("ACQ",
                        $"通讯读取瞬时失败({consecutiveFailures}/{MaxConsecutivePollFailures})，保留当前会话并跳过本拍: " +
                        $"cycle={state.CurrentCycleNumber}, {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // 异常/停止退出：先提交当前半轮已到达的网格点，再补发周期/会话结束事件，避免最多 1.3 秒数据静默丢失。
            if (state.SessionActive)
            {
                EmitPendingSamples(allowPartial: true, nextBracket: null);
                grid.ClearPending();
                ExecuteActions(state.BuildAbnormalShutdownActions());
            }
        }
    }

    /// <summary>
    /// 读取一拍全部通道；对瞬时链路故障（IO/套接字/超时）在本拍内短暂退避重试，
    /// 数据校验异常（<see cref="PlcDataValidationException"/>）与取消不做重试。
    /// </summary>
    private async Task<PlcChannelSnapshot> ReadSnapshotWithRetryAsync(
        IPlcClient client,
        AcquisitionSettings cfg,
        ChannelReadPlan plan,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await ReadAllChannelsAsync(client, cfg, plan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PlcDataValidationException)
            {
                throw;
            }
            catch (Exception ex) when (IsTransientPollFailure(ex) && attempt < MaxPollRetries)
            {
                Diagnostics.RecordRetry();
                AppFileLog.Warning("ACQ",
                    $"轮询读取瞬时失败，{PollRetryDelayMs}ms 后重试({attempt + 1}/{MaxPollRetries}): {ex.GetType().Name}: {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(PollRetryDelayMs), _timeProvider, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientPollFailure(Exception ex) =>
        ex is IOException or SocketException or TimeoutException;

    private static async Task<int> ReadTriggerAsync(
        IPlcClient client,
        AcquisitionSettings cfg,
        CancellationToken ct,
        IDictionary<string, PlcChannelReadback>? captured = null)
    {
        var map = XinjeAddressConverter.Convert(cfg.TriggerAddress, cfg.PlcSeries);
        if (map.Area == ModbusRegisterArea.Coil)
        {
            var coils = await client.ReadCoilsAsync(cfg.SlaveId, map.ModbusAddress, 1, ct).ConfigureAwait(false);
            var coilValue = coils[0] ? 1 : 0;
            if (captured is not null)
            {
                captured[PlcReadbackChannelKeys.Trigger] = new PlcChannelReadback(
                    coilValue,
                    coils[0] ? "线圈 ON" : "线圈 OFF",
                    IsCoil: true);
            }

            return coilValue;
        }

        var count = XinjeAddressConverter.GetRegisterCount(cfg.TriggerDataType);
        var regs = await client.ReadHoldingRegistersAsync(cfg.SlaveId, map.ModbusAddress, count, ct).ConfigureAwait(false);
        var decoded = RegisterValueDecoder.DecodeAsDouble(regs, cfg.TriggerDataType, cfg.ByteOrder);
        if (captured is not null)
        {
            captured[PlcReadbackChannelKeys.Trigger] = new PlcChannelReadback(decoded, FormatRegisterWords(regs));
        }

        return (int)Math.Round(decoded);
    }

    private static string FormatRegisterWords(ReadOnlySpan<ushort> registers)
    {
        if (registers.Length == 0)
        {
            return string.Empty;
        }

        var parts = new string[registers.Length];
        for (var i = 0; i < registers.Length; i++)
        {
            parts[i] = $"0x{registers[i]:X4}";
        }

        return string.Join(' ', parts);
    }

    private IPlcClient CreateClient(AcquisitionSettings settings)
    {
        var client = _clientFactory(settings.UseSimulator);
        if (client is SimulatedPlcClient simulator)
        {
            simulator.UpdateSettings(settings);
        }

        return client;
    }

    private const int MaxRegistersPerBatch = 100;

    /// <summary>单拍读取遇到瞬时链路故障（IO/套接字/超时）时的拍内重试次数。</summary>
    internal const int MaxPollRetries = 2;

    /// <summary>拍内重试前的短暂退避（毫秒），随虚拟时间基准等待。</summary>
    internal const int PollRetryDelayMs = 10;

    /// <summary>连续多少拍通讯失败后判定为 Error 并交由上层重连（次数内保留会话、只跳过该拍）。</summary>
    internal const int MaxConsecutivePollFailures = 3;

    /// <summary>单拍读取耗时超过该值记录一次慢轮询告警（最多每秒一条）。</summary>
    internal const double SlowPollWarningMilliseconds = 100d;

    /// <summary>固定采集/显示间隔：每 20 ms 采集并刷新一次。</summary>
    public const int FixedSampleIntervalMs = 20;

    /// <summary>表格写入间隔：报表/保存按 100 ms 取点（从 20 ms 采样流中按 100 ms 网格取点）。</summary>
    public const int TableSampleIntervalMs = 100;

    /// <summary>固定单轮时长（真实时间）：每轮从 100 ms 采到 1300 ms 后开启下一轮。</summary>
    public const int FixedRoundDurationMs = 1300;

    /// <summary>单轮写入表格的点数（1300 / 100 = 13）；轮次/周期/触发结束时仅提交已到达的网格点，不补造尾部。</summary>
    public const int SamplesPerRound = FixedRoundDurationMs / TableSampleIntervalMs;

    /// <summary>
    /// 相邻 100 ms 网格点允许的最大位置跳变默认值（mm）。实际阈值取设置项
    /// <see cref="AcquisitionSettings.PositionSpikeThresholdMm"/>（默认 150 mm，可按测试模式导入导出配置）。
    /// </summary>
    public const double MaxAdjacentGridPositionJumpMm = AcquisitionLimits.PositionSpikeThresholdMmDefault;

    /// <summary>
    /// 单轮网格点孤立位置尖峰处理（兼容旧调用）：中间尖峰按左右邻点重插值，轮首/轮尾尖峰剔除。
    /// 实现见 <see cref="RoundGridBuffer.RepairOrDropIsolatedSpikes"/>（按索引判定，不做值相等比较）。
    /// </summary>
    internal static IReadOnlyList<MeasurementSample> FilterIsolatedPositionSpikes(
        IReadOnlyList<MeasurementSample> samples,
        double maxAdjacentJumpMm = MaxAdjacentGridPositionJumpMm)
    {
        if (samples.Count < 3)
        {
            return samples.ToArray();
        }

        return RoundGridBuffer.RepairOrDropIsolatedSpikes(samples, maxAdjacentJumpMm).Samples;
    }

    private sealed record RuntimeConfig(AcquisitionSettings Settings, ChannelReadPlan Plan);

    private sealed class ReadBatch(ushort start, ushort length)
    {
        public ushort Start { get; } = start;
        public ushort Length { get; } = length;
    }

    private sealed class ChannelDescriptor(
        string key,
        ushort start,
        ushort count,
        PlcDataType dataType,
        int batchIndex,
        int offset)
    {
        public string Key { get; } = key;
        public ushort Start { get; } = start;
        public ushort Count { get; } = count;
        public PlcDataType DataType { get; } = dataType;
        public int BatchIndex { get; } = batchIndex;
        public int Offset { get; } = offset;
    }

    /// <summary>
    /// 按当前采集配置预计算出的通道读取计划：地址转换只做一次，轮询时仅执行批量读取与解码。
    /// </summary>
    private sealed class ChannelReadPlan
    {
        public required byte SlaveId { get; init; }
        public required ByteOrder32 ByteOrder { get; init; }
        public required bool IsCoilTrigger { get; init; }
        public required ushort TriggerCoilAddress { get; init; }
        public required ChannelDescriptor? Trigger { get; init; }
        public required ChannelDescriptor CycleCount { get; init; }
        public required ChannelDescriptor Distance { get; init; }
        public required ChannelDescriptor Pressure { get; init; }
        public required ChannelDescriptor Voltage { get; init; }
        public required ChannelDescriptor Current { get; init; }
        public required ChannelDescriptor Power { get; init; }
        public required ChannelDescriptor StartPosition { get; init; }
        public required ChannelDescriptor EndPosition { get; init; }
        public required ChannelDescriptor ForceDirection { get; init; }
        public required ReadBatch[] Batches { get; init; }
    }

    private static ChannelReadPlan BuildChannelPlan(AcquisitionSettings cfg)
    {
        var triggerMap = XinjeAddressConverter.Convert(cfg.TriggerAddress, cfg.PlcSeries);
        var isCoilTrigger = triggerMap.Area == ModbusRegisterArea.Coil;

        var rawChannels = new List<(string Key, ushort Start, ushort Count, PlcDataType Type)>(9);
        if (!isCoilTrigger)
        {
            rawChannels.Add((
                PlcReadbackChannelKeys.Trigger,
                triggerMap.ModbusAddress,
                XinjeAddressConverter.GetRegisterCount(cfg.TriggerDataType),
                cfg.TriggerDataType));
        }

        rawChannels.Add((PlcReadbackChannelKeys.CycleCount, XinjeAddressConverter.Convert(cfg.CycleCountAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.CycleCountDataType), cfg.CycleCountDataType));
        rawChannels.Add((PlcReadbackChannelKeys.Distance, XinjeAddressConverter.Convert(cfg.DistanceAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.DistanceDataType), cfg.DistanceDataType));
        rawChannels.Add((PlcReadbackChannelKeys.Pressure, XinjeAddressConverter.Convert(cfg.PressureAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.PressureDataType), cfg.PressureDataType));
        rawChannels.Add((PlcReadbackChannelKeys.Voltage, XinjeAddressConverter.Convert(cfg.VoltageAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.VoltageDataType), cfg.VoltageDataType));
        rawChannels.Add((PlcReadbackChannelKeys.Current, XinjeAddressConverter.Convert(cfg.CurrentAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.CurrentDataType), cfg.CurrentDataType));
        rawChannels.Add((PlcReadbackChannelKeys.Power, XinjeAddressConverter.Convert(cfg.PowerAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.PowerDataType), cfg.PowerDataType));
        rawChannels.Add((PlcReadbackChannelKeys.StartPosition, XinjeAddressConverter.Convert(cfg.StartPositionAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.StartPositionDataType), cfg.StartPositionDataType));
        rawChannels.Add((PlcReadbackChannelKeys.EndPosition, XinjeAddressConverter.Convert(cfg.EndPositionAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.EndPositionDataType), cfg.EndPositionDataType));
        rawChannels.Add((PlcReadbackChannelKeys.ForceDirection, XinjeAddressConverter.Convert(cfg.ForceDirectionAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.ForceDirectionDataType), cfg.ForceDirectionDataType));

        // Group nearby holding registers into minimal Modbus FC03 reads (max 100 registers per batch)
        var ordered = rawChannels.OrderBy(c => c.Start).ToList();
        var batches = new List<ReadBatch>(2);
        var descriptors = new Dictionary<string, ChannelDescriptor>(ordered.Count, StringComparer.Ordinal);
        var idx = 0;
        while (idx < ordered.Count)
        {
            var batchStart = ordered[idx].Start;
            var batchEnd = (int)ordered[idx].Start + ordered[idx].Count;
            var j = idx + 1;
            while (j < ordered.Count)
            {
                var nextEnd = (int)ordered[j].Start + ordered[j].Count;
                if (nextEnd - batchStart <= MaxRegistersPerBatch)
                {
                    batchEnd = Math.Max(batchEnd, nextEnd);
                    j++;
                }
                else
                {
                    break;
                }
            }

            var batchIndex = batches.Count;
            batches.Add(new ReadBatch(batchStart, (ushort)(batchEnd - batchStart)));
            for (var k = idx; k < j; k++)
            {
                var channel = ordered[k];
                descriptors[channel.Key] = new ChannelDescriptor(
                    channel.Key,
                    channel.Start,
                    channel.Count,
                    channel.Type,
                    batchIndex,
                    channel.Start - batchStart);
            }

            idx = j;
        }

        return new ChannelReadPlan
        {
            SlaveId = cfg.SlaveId,
            ByteOrder = cfg.ByteOrder,
            IsCoilTrigger = isCoilTrigger,
            TriggerCoilAddress = triggerMap.ModbusAddress,
            Trigger = descriptors.GetValueOrDefault(PlcReadbackChannelKeys.Trigger),
            CycleCount = descriptors[PlcReadbackChannelKeys.CycleCount],
            Distance = descriptors[PlcReadbackChannelKeys.Distance],
            Pressure = descriptors[PlcReadbackChannelKeys.Pressure],
            Voltage = descriptors[PlcReadbackChannelKeys.Voltage],
            Current = descriptors[PlcReadbackChannelKeys.Current],
            Power = descriptors[PlcReadbackChannelKeys.Power],
            StartPosition = descriptors[PlcReadbackChannelKeys.StartPosition],
            EndPosition = descriptors[PlcReadbackChannelKeys.EndPosition],
            ForceDirection = descriptors[PlcReadbackChannelKeys.ForceDirection],
            Batches = batches.ToArray()
        };
    }

    private static double DecodeChannel(
        ChannelDescriptor descriptor,
        ushort[][] batchRegisters,
        ByteOrder32 byteOrder,
        IDictionary<string, PlcChannelReadback>? captured)
    {
        var slice = batchRegisters[descriptor.BatchIndex].AsSpan(descriptor.Offset, descriptor.Count);
        var value = RegisterValueDecoder.DecodeAsDouble(slice, descriptor.DataType, byteOrder);
        if (captured is not null)
        {
            captured[descriptor.Key] = new PlcChannelReadback(value, FormatRegisterWords(slice));
        }

        return value;
    }

    private sealed record PlcChannelSnapshot(
        int TriggerValue,
        MeasurementReading Reading,
        IDictionary<string, PlcChannelReadback>? ChannelReadbacks);

    /// <summary>
    /// 一次性读取全部通道（触发值、采集次数、距离、压力、电压、电流、功率、起始/结束位置）。
    /// 保持寄存器通道按 Modbus 地址排序后合并为尽量少的 FC03 批量请求（单批跨度不超过 100 个寄存器）；
    /// 触发地址为线圈时单独走 FC01 读取。读取计划在设置更新时已预计算，轮询路径不再做地址转换与分组。
    /// </summary>
    private async Task<PlcChannelSnapshot> ReadAllChannelsAsync(
        IPlcClient client,
        AcquisitionSettings cfg,
        ChannelReadPlan plan,
        CancellationToken ct,
        IDictionary<string, PlcChannelReadback>? captured = null)
    {
        var triggerValue = 0;
        if (plan.IsCoilTrigger)
        {
            var coils = await client.ReadCoilsAsync(plan.SlaveId, plan.TriggerCoilAddress, 1, ct).ConfigureAwait(false);
            triggerValue = coils[0] ? 1 : 0;
            if (captured is not null)
            {
                captured[PlcReadbackChannelKeys.Trigger] = new PlcChannelReadback(
                    triggerValue,
                    coils[0] ? "线圈 ON" : "线圈 OFF",
                    IsCoil: true);
            }
        }

        var batches = plan.Batches;
        var batchRegisters = new ushort[batches.Length][];
        for (var i = 0; i < batches.Length; i++)
        {
            batchRegisters[i] = await client.ReadHoldingRegistersAsync(
                plan.SlaveId,
                batches[i].Start,
                batches[i].Length,
                ct).ConfigureAwait(false);
        }

        if (!plan.IsCoilTrigger)
        {
            triggerValue = (int)Math.Round(DecodeChannel(plan.Trigger!, batchRegisters, plan.ByteOrder, captured));
        }

        var rawCycleDouble = DecodeChannel(plan.CycleCount, batchRegisters, plan.ByteOrder, captured);
        if (!double.IsFinite(rawCycleDouble) || rawCycleDouble < 0 || rawCycleDouble > int.MaxValue)
        {
            throw new PlcDataValidationException(
                $"采集次数地址 {cfg.CycleCountAddress} 的值必须为非负整数，当前读取值为 {rawCycleDouble}。");
        }

        var rawCycleCount = (int)Math.Round(rawCycleDouble);
        if (Math.Abs(rawCycleDouble - rawCycleCount) > double.Epsilon)
        {
            throw new PlcDataValidationException(
                $"采集次数地址 {cfg.CycleCountAddress} 必须返回整数，当前读取值为 {rawCycleDouble}。");
        }

        var positionDecimals = PositionValueFormat.ClampDecimalPlaces(cfg.PositionDecimalPlaces);
        var distance = PositionValueFormat.FromRaw(DecodeChannel(plan.Distance, batchRegisters, plan.ByteOrder, captured), positionDecimals);
        var pressure = (float)DecodeChannel(plan.Pressure, batchRegisters, plan.ByteOrder, captured);
        var voltage = (float)DecodeChannel(plan.Voltage, batchRegisters, plan.ByteOrder, captured);
        var current = (float)DecodeChannel(plan.Current, batchRegisters, plan.ByteOrder, captured);
        var power = (float)DecodeChannel(plan.Power, batchRegisters, plan.ByteOrder, captured);
        var startPosition = PositionValueFormat.FromRaw(DecodeChannel(plan.StartPosition, batchRegisters, plan.ByteOrder, captured), positionDecimals);
        var endPosition = PositionValueFormat.FromRaw(DecodeChannel(plan.EndPosition, batchRegisters, plan.ByteOrder, captured), positionDecimals);
        var forceDirection = ForceDirectionExtensions.FromPlcValue(
            DecodeChannel(plan.ForceDirection, batchRegisters, plan.ByteOrder, captured));

        var reading = new MeasurementReading(
            RawCycleCount: rawCycleCount,
            Distance: distance,
            Pressure: pressure,
            Voltage: voltage,
            Current: current,
            Power: power,
            StartPosition: startPosition,
            EndPosition: endPosition,
            ForceDirection: forceDirection);

        return new PlcChannelSnapshot(triggerValue, reading, captured);
    }

    /// <summary>单拍读取到的寄存器值不合法（如周期号非整数/负数）：只跳过本拍，不视为断线。</summary>
    private sealed class PlcDataValidationException : Exception
    {
        public PlcDataValidationException(string message)
            : base(message)
        {
        }
    }

    private readonly record struct MeasurementReading(
        int RawCycleCount,
        double Distance,
        float Pressure,
        float Voltage,
        float Current,
        float Power,
        double StartPosition,
        double EndPosition,
        ForceDirection ForceDirection);

    private void SetState(AcquisitionState state)
    {
        State = state;
        InvokeSubscribersSafely(StateChanged, this, state, nameof(StateChanged));
    }

    /// <summary>
    /// 逐个调用事件订阅者并隔离其异常：UI 层回调抛错只记日志，不能冒泡到采集循环被
    /// 当成“通讯读取异常”而把状态打成 Error（那会触发误报“连接中断”并反复重连）。
    /// </summary>
    private static void InvokeSubscribersSafely<TEventArgs>(
        EventHandler<TEventArgs>? handler,
        object sender,
        TEventArgs args,
        string eventName)
    {
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<TEventArgs>)subscriber)(sender, args);
            }
            catch (Exception ex)
            {
                AppFileLog.Error("ACQ", $"事件回调异常({eventName}) 已忽略: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void InvokeSubscribersSafely(EventHandler? handler, object sender, string eventName)
    {
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler)subscriber)(sender, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                AppFileLog.Error("ACQ", $"事件回调异常({eventName}) 已忽略: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
    }
}
