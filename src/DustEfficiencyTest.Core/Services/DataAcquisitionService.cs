using System.Net;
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
    public bool IsInPositionRange => Distance > 0;
}

public sealed class DataAcquisitionService : IAsyncDisposable
{
    private readonly Func<bool, IPlcClient> _clientFactory;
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
    {
        _clientFactory = clientFactory;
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
            if (_timer is not null)
            {
                _timer.Period = TimeSpan.FromMilliseconds(FixedSampleIntervalMs);
            }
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
        if (settings.SampleIntervalMs is < (int)AcquisitionLimits.SampleIntervalMsMin
            or > (int)AcquisitionLimits.SampleIntervalMsMax)
        {
            throw new ArgumentException("采集时间间隔必须在 20ms ~ 60000ms 之间。");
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
        UpdateSettings(settings);
        await DisconnectAsync().ConfigureAwait(false);

        var client = CreateClient(settings);
        await client.ConnectAsync(settings.IpAddress, settings.Port, cancellationToken).ConfigureAwait(false);
        _activeClient = client;
        SetState(AcquisitionState.ConnectedIdle);
    }

    public async Task DisconnectAsync()
    {
        await StopMonitoringAsync().ConfigureAwait(false);

        if (_activeClient is not null)
        {
            await _activeClient.DisconnectAsync().ConfigureAwait(false);
            if (_activeClient is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync().ConfigureAwait(false);
            }
            _activeClient = null;
        }

        SetState(AcquisitionState.Disconnected);
    }

    public void StartMonitoring()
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

        _loopCts = new CancellationTokenSource();
        _timer = new PeriodicTimer(TimeSpan.FromMilliseconds(FixedSampleIntervalMs));
        SetState(AcquisitionState.MonitoringTrigger);
        _loopTask = Task.Run(() => RunPollingLoopAsync(_loopCts.Token));
    }

    public async Task StopMonitoringAsync()
    {
        if (_loopCts is not null)
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
        }

        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            _loopTask = null;
        }

        _timer?.Dispose();
        _timer = null;
        _loopCts?.Dispose();
        _loopCts = null;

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
        var client = CreateClient(settings);
        // 测试注入的共享 IPlcClient 实例与当前轮询共用时，不能再连接或释放它，否则会中断采集。
        var ownsClient = !ReferenceEquals(client, _activeClient) || !client.IsConnected;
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

    private async Task RunPollingLoopAsync(CancellationToken ct)
    {
        var hasExistingSession = false;
        var sessionActive = false;
        var cycleActive = false;
        long totalSampleCount = 0;
        var cyclesInSession = 0;
        var currentCycleNumber = 0;
        var lastEffectiveCycle = 0;
        var samplesInCycle = 0;
        var zeroCycleLatched = false;
        var trackedGeneration = Volatile.Read(ref _sessionGeneration);
        var sessionStopwatch = new Stopwatch();
        var cycleStopwatch = new Stopwatch();
        // 当前 1300 ms 轮次内按 20 ms 采到的全部点；一轮结束或周期切换时对 20 ms 原始流做
        // 线性插值，按 100 ms 网格（100 → 1300 ms）发布 13 个时间严格对齐的表格点给界面样本/
        // 数据库/报表；启动信号=0 时未满 1300 ms 的整轮丢弃。
        var pendingSamples = new List<RoundSample>(FixedRoundDurationMs / FixedSampleIntervalMs + 2);
        var currentRoundIndex = 0;

        void EmitPendingSamples(bool allowPartial, RoundSample? nextBracket = null)
        {
            if (pendingSamples.Count == 0)
            {
                return;
            }

            var roundBaseMs = currentRoundIndex * FixedRoundDurationMs;
            var roundSamples = new List<MeasurementSample>(SamplesPerRound);
            for (var gridIndex = 0; gridIndex < SamplesPerRound; gridIndex++)
            {
                var targetMs = (gridIndex + 1) * TableSampleIntervalMs;

                // 找到把 targetMs 夹在中间的两个 20 ms 原始点；网格点由二者线性插值得到，
                // 使发布样本的时间严格落在 100 ms 网格上，位置与名义时间步长一一对应。
                RoundSample? left = null;
                RoundSample? right = null;
                for (var i = 0; i < pendingSamples.Count; i++)
                {
                    var candidate = pendingSamples[i];
                    if (candidate.RoundElapsedMs <= targetMs)
                    {
                        left = candidate;
                    }
                    else
                    {
                        right = candidate;
                        break;
                    }
                }

                // 1300 ms 目标点位于轮末，本轮最后一个 20 ms 点约在 1280 ms，
                // 需用下一轮首个 20 ms 点（时间折算到本轮）作为右邻点插值。
                if (right is null && nextBracket is RoundSample bracket)
                {
                    right = bracket;
                }

                if (left is null)
                {
                    // 本轮开头没有落在 100 ms 网格之前的原始点（轮询卡顿/轮首延迟）。
                    // 绝不借用上一轮末点或右侧点伪造网格点——否则上一段末位置（如 591.2 mm）
                    // 会被当成新一轮首点写进表格/报表，整轮时序已错位，直接整轮丢弃。
                    var firstRaw = pendingSamples[0];
                    var lastRaw = pendingSamples[^1];
                    AppFileLog.Warning("ACQ",
                        $"轮次丢弃(轮首缺左邻点): cycle={currentCycleNumber}, roundIndex={currentRoundIndex}, pending={pendingSamples.Count}, " +
                        $"firstRoundMs={firstRaw.RoundElapsedMs:F0}, lastRoundMs={lastRaw.RoundElapsedMs:F0}, " +
                        $"firstDist={firstRaw.Sample.Distance:F2}, lastDist={lastRaw.Sample.Distance:F2}");
                    pendingSamples.Clear();
                    return;
                }

                if (right is null)
                {
                    // 周期切换导致的半轮：只保留已到达网格点附近（≤ 半格）的最后一个点，不硬凑未到达的格点。
                    if (!allowPartial ||
                        targetMs - left.Value.RoundElapsedMs > TableSampleIntervalMs / 2d)
                    {
                        continue;
                    }

                    right = left;
                }

                roundSamples.Add(TableSampleGrid.Interpolate(
                    left.Value.Sample,
                    left.Value.RoundElapsedMs,
                    right.Value.Sample,
                    right.Value.RoundElapsedMs,
                    targetMs,
                    roundBaseMs));
            }

            var acceptedSamples = FilterIsolatedPositionSpikes(roundSamples);
            if (acceptedSamples.Count < roundSamples.Count)
            {
                var removed = roundSamples
                    .Where(sample => !acceptedSamples.Contains(sample))
                    .Select(sample => $"{sample.CycleElapsedMs:F0}ms@{sample.Distance:F1}mm");
                AppFileLog.Warning("ACQ",
                    $"剔除孤立位置尖峰: cycle={currentCycleNumber}, roundIndex={currentRoundIndex}, removed=[{string.Join(", ", removed)}]");
            }

            foreach (var sample in acceptedSamples)
            {
                totalSampleCount++;
                samplesInCycle++;
                InvokeSubscribersSafely(
                    SampleReceived,
                    this,
                    sample with { SampleIndex = totalSampleCount },
                    nameof(SampleReceived));
            }

            pendingSamples.Clear();
        }

        try
        {
            while (!ct.IsCancellationRequested && _timer is not null && await _timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var client = _activeClient;
                if (client is null || !client.IsConnected)
                {
                    SetState(AcquisitionState.Disconnected);
                    break;
                }

                var runtime = _runtime;
                var cfg = runtime.Settings;
                var plan = runtime.Plan;

                try
                {
                    var currentGeneration = Volatile.Read(ref _sessionGeneration);
                    if (currentGeneration != trackedGeneration)
                    {
                        trackedGeneration = currentGeneration;
                        hasExistingSession = false;
                        lastEffectiveCycle = 0;
                        zeroCycleLatched = false;
                    }

                    // 每个采样周期都一次性读取全部通道（触发值、采集次数及全部测量量），
                    // 使状态判断与样本数据来自同一份 PLC 寄存器快照。
                    var pollStarted = Stopwatch.GetTimestamp();
                    var snapshot = await ReadAllChannelsAsync(client, cfg, plan, ct).ConfigureAwait(false);
                    var triggerValue = snapshot.TriggerValue;
                    var reading = snapshot.Reading;
                    var readAt = DateTime.Now;
                    var pollElapsedMs = Stopwatch.GetElapsedTime(pollStarted).TotalMilliseconds;
                    if (pollElapsedMs > 100d)
                    {
                        AppFileLog.Warning("ACQ",
                            $"轮询耗时异常: {pollElapsedMs:F0}ms, cycle={currentCycleNumber}, trigger={triggerValue}, " +
                            $"rawCycle={reading.RawCycleCount}, distance={reading.Distance:F2}");
                    }
                    InvokeSubscribersSafely(TriggerValueUpdated, this, triggerValue, nameof(TriggerValueUpdated));
                    InvokeSubscribersSafely(
                        LiveReadingsReceived,
                        this,
                        new LiveReadingsEventArgs
                        {
                            Timestamp = readAt,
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

                    if (!cycleActive && triggerValue == cfg.TriggerStartValue)
                    {
                        var rawCycle = reading.RawCycleCount;
                        var isZeroCycle = rawCycle <= 0;
                        var effectiveCycle = isZeroCycle ? 1 : rawCycle;
                        zeroCycleLatched = isZeroCycle;

                        if (isZeroCycle || !hasExistingSession || effectiveCycle <= lastEffectiveCycle)
                        {
                            hasExistingSession = true;
                            sessionActive = true;
                            totalSampleCount = 0;
                            cyclesInSession = 1;
                            currentCycleNumber = effectiveCycle;
                            lastEffectiveCycle = effectiveCycle;
                            sessionStopwatch.Restart();

                            InvokeSubscribersSafely(
                                SessionStarted,
                                this,
                                new AcquisitionSessionStartedEventArgs
                                {
                                    StartTime = DateTime.Now,
                                    SettingsSnapshot = cfg.Clone(),
                                    TargetCycleCount = currentCycleNumber
                                },
                                nameof(SessionStarted));
                            AppFileLog.Info("ACQ",
                                $"会话开始(触发上升沿): cycle={currentCycleNumber}, trigger={triggerValue}, rawCycle={reading.RawCycleCount}, distance={reading.Distance:F2}, forceDir={reading.ForceDirection}");
                        }
                        else
                        {
                            sessionActive = true;
                            cyclesInSession++;
                            currentCycleNumber = effectiveCycle;
                            lastEffectiveCycle = effectiveCycle;

                            InvokeSubscribersSafely(
                                SessionResumed,
                                this,
                                new AcquisitionSessionStartedEventArgs
                                {
                                    StartTime = DateTime.Now,
                                    SettingsSnapshot = cfg.Clone(),
                                    TargetCycleCount = currentCycleNumber
                                },
                                nameof(SessionResumed));
                            AppFileLog.Info("ACQ",
                                $"会话续测(触发上升沿): cycle={currentCycleNumber}, rawCycle={reading.RawCycleCount}, distance={reading.Distance:F2}");
                        }

                        cycleActive = true;
                        samplesInCycle = 0;
                        pendingSamples.Clear();
                        currentRoundIndex = 0;
                        cycleStopwatch.Restart();
                        SetState(AcquisitionState.Acquiring);

                        InvokeSubscribersSafely(
                            CycleStarted,
                            this,
                            new AcquisitionCycleStartedEventArgs
                            {
                                CycleNumber = currentCycleNumber,
                                TargetCycleCount = currentCycleNumber
                            },
                            nameof(CycleStarted));

                        // 检测到启动信号的这一拍视为 1300 ms 时间窗的起点，不采样；首个采样点在本拍之后 20 ms。
                        continue;
                    }
                    else if (cycleActive && triggerValue == cfg.TriggerStopValue)
                    {
                        // 启动信号=0：当前 1300 ms 轮次未采满则整轮丢弃（不发布、不落库）。
                        AppFileLog.Info("ACQ",
                            $"触发结束: cycle={currentCycleNumber}, samplesInCycle={samplesInCycle}, totalSamples={totalSampleCount}, discardedPending={pendingSamples.Count}");
                        pendingSamples.Clear();
                        cycleActive = false;
                        cycleStopwatch.Stop();
                        sessionActive = false;
                        sessionStopwatch.Stop();

                        InvokeSubscribersSafely(
                            CycleCompleted,
                            this,
                            new AcquisitionCycleCompletedEventArgs
                            {
                                CycleNumber = currentCycleNumber,
                                TargetCycleCount = currentCycleNumber,
                                SamplesInCycle = samplesInCycle,
                                TotalSampleCount = totalSampleCount
                            },
                            nameof(CycleCompleted));

                        InvokeSubscribersSafely(
                            SessionCompleted,
                            this,
                            new AcquisitionSessionCompletedEventArgs
                            {
                                EndTime = DateTime.Now,
                                SampleCount = totalSampleCount,
                                CompletedCycleCount = cyclesInSession,
                                TargetCycleCount = currentCycleNumber,
                                TargetReached = true
                            },
                            nameof(SessionCompleted));

                        SetState(AcquisitionState.MonitoringTrigger);
                        continue;
                    }
                    else if (!cycleActive)
                    {
                        // 空闲时只记录“次数已归零/新测试已复位”的状态，不在此时清空界面曲线；
                        // 等下一次读取到采集触发条件（触发上升沿）时再按新测试开启会话并清空旧曲线，
                        // 避免试验结束后 PLC 自动归零就把结果曲线清掉、来不及查看或导出。
                        var rawCycle = reading.RawCycleCount;
                        if (rawCycle <= 0)
                        {
                            if (!zeroCycleLatched)
                            {
                                zeroCycleLatched = true;
                                if (hasExistingSession)
                                {
                                    hasExistingSession = false;
                                    lastEffectiveCycle = 0;
                                    totalSampleCount = 0;
                                    cyclesInSession = 0;
                                    currentCycleNumber = 0;
                                    samplesInCycle = 0;
                                }
                            }
                        }
                        else
                        {
                            zeroCycleLatched = false;
                        }
                    }

                    if (cycleActive)
                    {
                        var isZeroCycle = reading.RawCycleCount <= 0;
                        var resetByZeroCycle = isZeroCycle && !zeroCycleLatched;
                        zeroCycleLatched = isZeroCycle;
                        var effectiveCycle = isZeroCycle ? 1 : reading.RawCycleCount;
                        var cycleBoundaryThisTick = false;

                        if (resetByZeroCycle || effectiveCycle < lastEffectiveCycle)
                        {
                            // 周期/会话切换：先提交旧周期当前轮次已到达 100 ms 网格的点，再关闭旧周期。
                            AppFileLog.Warning("ACQ",
                                $"周期回退/归零切换: oldCycle={currentCycleNumber}, newCycle={effectiveCycle}, resetByZeroCycle={resetByZeroCycle}, rawCycle={reading.RawCycleCount}");
                            EmitPendingSamples(allowPartial: true);
                            InvokeSubscribersSafely(
                                CycleCompleted,
                                this,
                                new AcquisitionCycleCompletedEventArgs
                                {
                                    CycleNumber = currentCycleNumber,
                                    TargetCycleCount = currentCycleNumber,
                                    SamplesInCycle = samplesInCycle,
                                    TotalSampleCount = totalSampleCount
                                },
                                nameof(CycleCompleted));

                            InvokeSubscribersSafely(
                                SessionCompleted,
                                this,
                                new AcquisitionSessionCompletedEventArgs
                                {
                                    EndTime = DateTime.Now,
                                    SampleCount = totalSampleCount,
                                    CompletedCycleCount = cyclesInSession,
                                    TargetCycleCount = currentCycleNumber,
                                    TargetReached = true
                                },
                                nameof(SessionCompleted));

                            totalSampleCount = 0;
                            cyclesInSession = 1;
                            currentCycleNumber = effectiveCycle;
                            lastEffectiveCycle = effectiveCycle;
                            samplesInCycle = 0;
                            currentRoundIndex = 0;
                            sessionStopwatch.Restart();
                            cycleStopwatch.Restart();

                            InvokeSubscribersSafely(
                                SessionStarted,
                                this,
                                new AcquisitionSessionStartedEventArgs
                                {
                                    StartTime = DateTime.Now,
                                    SettingsSnapshot = cfg.Clone(),
                                    TargetCycleCount = currentCycleNumber
                                },
                                nameof(SessionStarted));

                            InvokeSubscribersSafely(
                                CycleStarted,
                                this,
                                new AcquisitionCycleStartedEventArgs
                                {
                                    CycleNumber = currentCycleNumber,
                                    TargetCycleCount = currentCycleNumber
                                },
                                nameof(CycleStarted));
                            cycleBoundaryThisTick = true;
                        }
                        else if (effectiveCycle > lastEffectiveCycle)
                        {
                            AppFileLog.Info("ACQ",
                                $"周期递增: {lastEffectiveCycle}->{effectiveCycle}, cycleElapsedMs={cycleStopwatch.Elapsed.TotalMilliseconds:F0}, roundIndex={currentRoundIndex}");
                            EmitPendingSamples(allowPartial: true);
                            InvokeSubscribersSafely(
                                CycleCompleted,
                                this,
                                new AcquisitionCycleCompletedEventArgs
                                {
                                    CycleNumber = currentCycleNumber,
                                    TargetCycleCount = currentCycleNumber,
                                    SamplesInCycle = samplesInCycle,
                                    TotalSampleCount = totalSampleCount
                                },
                                nameof(CycleCompleted));

                            cyclesInSession++;
                            currentCycleNumber = effectiveCycle;
                            lastEffectiveCycle = effectiveCycle;
                            samplesInCycle = 0;
                            currentRoundIndex = 0;
                            cycleStopwatch.Restart();

                            InvokeSubscribersSafely(
                                CycleStarted,
                                this,
                                new AcquisitionCycleStartedEventArgs
                                {
                                    CycleNumber = currentCycleNumber,
                                    TargetCycleCount = currentCycleNumber
                                },
                                nameof(CycleStarted));
                            cycleBoundaryThisTick = true;
                        }

                        if (!cycleBoundaryThisTick)
                        {
                            var cycleElapsedMs = cycleStopwatch.Elapsed.TotalMilliseconds;
                            var roundIndex = (int)Math.Floor(cycleElapsedMs / FixedRoundDurationMs);
                            var roundElapsedMs = cycleElapsedMs - roundIndex * FixedRoundDurationMs;

                            var sample = new MeasurementSample(
                                SampleIndex: 0,
                                Timestamp: DateTime.Now,
                                ElapsedMs: Math.Round(sessionStopwatch.Elapsed.TotalMilliseconds, 1),
                                TriggerValue: triggerValue,
                                Distance: reading.Distance,
                                Pressure: reading.Pressure,
                                Voltage: reading.Voltage,
                                Current: reading.Current,
                                Power: reading.Power,
                                CycleNumber: currentCycleNumber,
                                CycleElapsedMs: Math.Round(cycleElapsedMs, 1),
                                ScaleWeight: 0f,
                                StartPosition: reading.StartPosition,
                                EndPosition: reading.EndPosition,
                                ForceDirection: reading.ForceDirection);

                            if (roundIndex > currentRoundIndex)
                            {
                                // 到达 1300 ms：以本拍（下一轮首个 20 ms 点，时间折算到上一轮）作为
                                // 1300 ms 网格点的右邻点，把上一轮插值出的 13 个表格点一次性提交。
                                var roundDelta = roundIndex - currentRoundIndex;
                                var bracketElapsedMs = roundElapsedMs + roundDelta * FixedRoundDurationMs;
                                if (roundDelta > 1)
                                {
                                    AppFileLog.Warning("ACQ",
                                        $"轮次跳变: cycle={currentCycleNumber}, round {currentRoundIndex}->{roundIndex}, delta={roundDelta}, roundElapsedMs={roundElapsedMs:F0}");
                                }

                                EmitPendingSamples(allowPartial: false, new RoundSample(sample, bracketElapsedMs));
                                currentRoundIndex = roundIndex;
                            }

                            // 20 ms 采样先进入本轮缓冲（供 100 ms 网格插值写入表格/落库），
                            // 同时发布到实时显示流，让界面曲线/卡片按 20 ms 刷新。
                            pendingSamples.Add(new RoundSample(sample, roundElapsedMs));
                            InvokeSubscribersSafely(DisplaySampleReceived, this, sample, nameof(DisplaySampleReceived));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppFileLog.Error("ACQ", $"通讯读取异常: cycle={currentCycleNumber}, state={State}", ex);
                    SetState(AcquisitionState.Error);
                    InvokeSubscribersSafely(ErrorOccurred, this, $"通讯读取异常: {ex.Message}", nameof(ErrorOccurred));
                    break;
                }
            }
        }
        finally
        {
            if (sessionActive)
            {
                cycleStopwatch.Stop();
                sessionStopwatch.Stop();
                if (cycleActive)
                {
                    InvokeSubscribersSafely(
                        CycleCompleted,
                        this,
                        new AcquisitionCycleCompletedEventArgs
                        {
                            CycleNumber = currentCycleNumber,
                            TargetCycleCount = currentCycleNumber,
                            SamplesInCycle = samplesInCycle,
                            TotalSampleCount = totalSampleCount
                        },
                        nameof(CycleCompleted));
                }

                InvokeSubscribersSafely(
                    SessionCompleted,
                    this,
                    new AcquisitionSessionCompletedEventArgs
                    {
                        EndTime = DateTime.Now,
                        SampleCount = totalSampleCount,
                        CompletedCycleCount = cyclesInSession,
                        TargetCycleCount = currentCycleNumber,
                        TargetReached = false
                    },
                    nameof(SessionCompleted));
            }
        }
    }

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

    /// <summary>固定采集/显示间隔：每 20 ms 采集并刷新一次。</summary>
    public const int FixedSampleIntervalMs = 20;

    /// <summary>表格写入间隔：报表/保存按 100 ms 取点（从 20 ms 采样流中按 100 ms 网格取点）。</summary>
    public const int TableSampleIntervalMs = 100;

    /// <summary>固定单轮时长（真实时间）：每轮从 100 ms 采到 1300 ms 后开启下一轮。</summary>
    public const int FixedRoundDurationMs = 1300;

    /// <summary>单轮写入表格的点数（1300 / 100 = 13）；同一轮未满时遇到启动信号=0 整轮丢弃。</summary>
    public const int SamplesPerRound = FixedRoundDurationMs / TableSampleIntervalMs;

    /// <summary>
    /// 相邻 100 ms 网格点允许的最大位置跳变（mm）。正常行程约 50 mm/格，超过该阈值的孤立突变
    /// （例如轮首读到上一段末位置 591.2 mm）判定为无效尖峰并在发布前剔除。
    /// </summary>
    public const double MaxAdjacentGridPositionJumpMm = 150d;

    /// <summary>
    /// 剔除单轮网格点中的孤立位置尖峰：某点与前后相邻点都相差超过阈值、而前后两点彼此正常，
    /// 说明该点不属于本轮正常轨迹（典型为上一段残留位置或单点跳读），直接丢弃；
    /// 正常起止点、连续单调轨迹与整轮均匀数据不受影响。
    /// </summary>
    internal static IReadOnlyList<MeasurementSample> FilterIsolatedPositionSpikes(
        IReadOnlyList<MeasurementSample> samples)
    {
        if (samples.Count < 3)
        {
            return samples.ToArray();
        }

        var count = samples.Count;
        var keep = new bool[count];
        Array.Fill(keep, true);
        double Jump(int a, int b) => Math.Abs(samples[a].Distance - samples[b].Distance);

        // 中间孤立尖峰：与左右邻点都超阈值。
        for (var i = 1; i < count - 1; i++)
        {
            if (Jump(i, i - 1) > MaxAdjacentGridPositionJumpMm &&
                Jump(i, i + 1) > MaxAdjacentGridPositionJumpMm)
            {
                keep[i] = false;
            }
        }

        // 轮首尖峰：首点远离第二点，而第二点与第三点过渡正常。
        if (Jump(0, 1) > MaxAdjacentGridPositionJumpMm &&
            Jump(1, 2) <= MaxAdjacentGridPositionJumpMm)
        {
            keep[0] = false;
        }

        // 轮尾尖峰：末点远离倒数第二点，而倒数第二点与倒数第三点过渡正常。
        if (Jump(count - 1, count - 2) > MaxAdjacentGridPositionJumpMm &&
            Jump(count - 2, count - 3) <= MaxAdjacentGridPositionJumpMm)
        {
            keep[count - 1] = false;
        }

        var result = new List<MeasurementSample>(count);
        for (var i = 0; i < count; i++)
        {
            if (keep[i])
            {
                result.Add(samples[i]);
            }
        }

        return result;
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
            throw new InvalidOperationException(
                $"采集次数地址 {cfg.CycleCountAddress} 的值必须为非负整数，当前读取值为 {rawCycleDouble}。");
        }

        var rawCycleCount = (int)Math.Round(rawCycleDouble);
        if (Math.Abs(rawCycleDouble - rawCycleCount) > double.Epsilon)
        {
            throw new InvalidOperationException(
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

    /// <summary>本轮缓冲中的 20 ms 采样点及其相对本轮起点的毫秒偏移。</summary>
    private readonly record struct RoundSample(MeasurementSample Sample, double RoundElapsedMs);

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
