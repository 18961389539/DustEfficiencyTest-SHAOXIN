using System.Net;
using System.Diagnostics;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;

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
}

public sealed record PlcChannelReadback(
    double Value,
    string RawRegisters,
    bool IsCoil = false);

public sealed record PlcReadbackResult(
    int TriggerValue,
    int CycleCount,
    int Distance,
    float Pressure,
    float Voltage,
    float Current,
    float Power,
    int StartPosition,
    int EndPosition,
    IReadOnlyDictionary<string, PlcChannelReadback> ChannelReadbacks);

/// <summary>
/// 每个轮询周期读取到的实时数值，无论当前是否处于采集周期内都会发布，
/// 供主页参数卡片实时刷新使用（不产生曲线采样点）。
/// </summary>
public sealed class LiveReadingsEventArgs : EventArgs
{
    public DateTime Timestamp { get; init; }
    public int Distance { get; init; }
    public float Pressure { get; init; }
    public float Voltage { get; init; }
    public float Current { get; init; }
    public float Power { get; init; }
    public int StartPosition { get; init; }
    public int EndPosition { get; init; }
    public bool IsInPositionRange => Distance > StartPosition && Distance < EndPosition;
}

public sealed class DataAcquisitionService : IAsyncDisposable
{
    private readonly Func<bool, IPlcClient> _clientFactory;
    private IPlcClient? _activeClient;
    private AcquisitionSettings _settings = new();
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
    public event EventHandler<AcquisitionSessionStartedEventArgs>? SessionStarted;
    public event EventHandler<AcquisitionSessionStartedEventArgs>? SessionResumed;
    public event EventHandler<AcquisitionCycleStartedEventArgs>? CycleStarted;
    public event EventHandler<AcquisitionCycleCompletedEventArgs>? CycleCompleted;
    public event EventHandler<MeasurementSample>? SampleReceived;
    public event EventHandler<AcquisitionSessionCompletedEventArgs>? SessionCompleted;
    public event EventHandler? CycleCountReset;
    public event EventHandler<string>? ErrorOccurred;

    public DataAcquisitionService(Func<bool, IPlcClient> clientFactory)
    {
        _clientFactory = clientFactory;
    }

    public AcquisitionSettings CurrentSettings
    {
        get
        {
            lock (_syncLock)
            {
                return _settings.Clone();
            }
        }
    }

    public void UpdateSettings(AcquisitionSettings newSettings)
    {
        ValidateSettings(newSettings);

        lock (_syncLock)
        {
            _settings = newSettings.Clone();
            if (_timer is not null)
            {
                _timer.Period = TimeSpan.FromMilliseconds(Math.Clamp(_settings.SampleIntervalMs, 20, 60000));
            }
            if (_activeClient is SimulatedPlcClient sim)
            {
                sim.UpdateSettings(_settings);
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
        _timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Clamp(settings.SampleIntervalMs, 20, 60000)));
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
        var snapshot = await ReadAllChannelsAsync(client, settings, cancellationToken, channelReadbacks).ConfigureAwait(false);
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
            channelReadbacks);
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

                var cfg = CurrentSettings;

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
                    var snapshot = await ReadAllChannelsAsync(client, cfg, ct).ConfigureAwait(false);
                    var triggerValue = snapshot.TriggerValue;
                    var reading = snapshot.Reading;
                    var readAt = DateTime.Now;
                    TriggerValueUpdated?.Invoke(this, triggerValue);
                    LiveReadingsReceived?.Invoke(this, new LiveReadingsEventArgs
                    {
                        Timestamp = readAt,
                        Distance = reading.Distance,
                        Pressure = reading.Pressure,
                        Voltage = reading.Voltage,
                        Current = reading.Current,
                        Power = reading.Power,
                        StartPosition = reading.StartPosition,
                        EndPosition = reading.EndPosition
                    });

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

                            SessionStarted?.Invoke(this, new AcquisitionSessionStartedEventArgs
                            {
                                StartTime = DateTime.Now,
                                SettingsSnapshot = cfg.Clone(),
                                TargetCycleCount = currentCycleNumber
                            });
                        }
                        else
                        {
                            sessionActive = true;
                            cyclesInSession++;
                            currentCycleNumber = effectiveCycle;
                            lastEffectiveCycle = effectiveCycle;

                            SessionResumed?.Invoke(this, new AcquisitionSessionStartedEventArgs
                            {
                                StartTime = DateTime.Now,
                                SettingsSnapshot = cfg.Clone(),
                                TargetCycleCount = currentCycleNumber
                            });
                        }

                        cycleActive = true;
                        samplesInCycle = 0;
                        cycleStopwatch.Restart();
                        SetState(AcquisitionState.Acquiring);

                        CycleStarted?.Invoke(this, new AcquisitionCycleStartedEventArgs
                        {
                            CycleNumber = currentCycleNumber,
                            TargetCycleCount = currentCycleNumber
                        });
                    }
                    else if (cycleActive && triggerValue == cfg.TriggerStopValue)
                    {
                        cycleActive = false;
                        cycleStopwatch.Stop();
                        sessionActive = false;
                        sessionStopwatch.Stop();

                        CycleCompleted?.Invoke(this, new AcquisitionCycleCompletedEventArgs
                        {
                            CycleNumber = currentCycleNumber,
                            TargetCycleCount = currentCycleNumber,
                            SamplesInCycle = samplesInCycle,
                            TotalSampleCount = totalSampleCount
                        });

                        SessionCompleted?.Invoke(this, new AcquisitionSessionCompletedEventArgs
                        {
                            EndTime = DateTime.Now,
                            SampleCount = totalSampleCount,
                            CompletedCycleCount = cyclesInSession,
                            TargetCycleCount = currentCycleNumber,
                            TargetReached = true
                        });

                        SetState(AcquisitionState.MonitoringTrigger);
                        continue;
                    }
                    else if (!cycleActive)
                    {
                        // Idle: keep watching the cycle count so that resetting it to 0 on the PLC
                        // clears any curves still displayed from the previous test.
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
                                    CycleCountReset?.Invoke(this, EventArgs.Empty);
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

                        if (resetByZeroCycle || effectiveCycle < lastEffectiveCycle)
                        {
                            CycleCompleted?.Invoke(this, new AcquisitionCycleCompletedEventArgs
                            {
                                CycleNumber = currentCycleNumber,
                                TargetCycleCount = currentCycleNumber,
                                SamplesInCycle = samplesInCycle,
                                TotalSampleCount = totalSampleCount
                            });

                            SessionCompleted?.Invoke(this, new AcquisitionSessionCompletedEventArgs
                            {
                                EndTime = DateTime.Now,
                                SampleCount = totalSampleCount,
                                CompletedCycleCount = cyclesInSession,
                                TargetCycleCount = currentCycleNumber,
                                TargetReached = true
                            });

                            totalSampleCount = 0;
                            cyclesInSession = 1;
                            currentCycleNumber = effectiveCycle;
                            lastEffectiveCycle = effectiveCycle;
                            samplesInCycle = 0;
                            sessionStopwatch.Restart();
                            cycleStopwatch.Restart();

                            SessionStarted?.Invoke(this, new AcquisitionSessionStartedEventArgs
                            {
                                StartTime = DateTime.Now,
                                SettingsSnapshot = cfg.Clone(),
                                TargetCycleCount = currentCycleNumber
                            });

                            CycleStarted?.Invoke(this, new AcquisitionCycleStartedEventArgs
                            {
                                CycleNumber = currentCycleNumber,
                                TargetCycleCount = currentCycleNumber
                            });
                        }
                        else if (effectiveCycle > lastEffectiveCycle)
                        {
                            CycleCompleted?.Invoke(this, new AcquisitionCycleCompletedEventArgs
                            {
                                CycleNumber = currentCycleNumber,
                                TargetCycleCount = currentCycleNumber,
                                SamplesInCycle = samplesInCycle,
                                TotalSampleCount = totalSampleCount
                            });

                            cyclesInSession++;
                            currentCycleNumber = effectiveCycle;
                            lastEffectiveCycle = effectiveCycle;
                            samplesInCycle = 0;
                            cycleStopwatch.Restart();

                            CycleStarted?.Invoke(this, new AcquisitionCycleStartedEventArgs
                            {
                                CycleNumber = currentCycleNumber,
                                TargetCycleCount = currentCycleNumber
                            });
                        }

                        totalSampleCount++;
                        samplesInCycle++;

                        var sample = new MeasurementSample(
                            SampleIndex: totalSampleCount,
                            Timestamp: DateTime.Now,
                            ElapsedMs: Math.Round(sessionStopwatch.Elapsed.TotalMilliseconds, 1),
                            TriggerValue: triggerValue,
                            Distance: reading.Distance,
                            Pressure: reading.Pressure,
                            Voltage: reading.Voltage,
                            Current: reading.Current,
                            Power: reading.Power,
                            CycleNumber: currentCycleNumber,
                            CycleElapsedMs: Math.Round(cycleStopwatch.Elapsed.TotalMilliseconds, 1),
                            ScaleWeight: 0f,
                            StartPosition: reading.StartPosition,
                            EndPosition: reading.EndPosition);

                        SampleReceived?.Invoke(this, sample);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetState(AcquisitionState.Error);
                    ErrorOccurred?.Invoke(this, $"通讯读取异常: {ex.Message}");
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
                    CycleCompleted?.Invoke(this, new AcquisitionCycleCompletedEventArgs
                    {
                        CycleNumber = currentCycleNumber,
                        TargetCycleCount = currentCycleNumber,
                        SamplesInCycle = samplesInCycle,
                        TotalSampleCount = totalSampleCount
                    });
                }

                SessionCompleted?.Invoke(this, new AcquisitionSessionCompletedEventArgs
                {
                    EndTime = DateTime.Now,
                    SampleCount = totalSampleCount,
                    CompletedCycleCount = cyclesInSession,
                    TargetCycleCount = currentCycleNumber,
                    TargetReached = false
                });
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

    private sealed record PlcChannelSnapshot(
        int TriggerValue,
        MeasurementReading Reading,
        IDictionary<string, PlcChannelReadback>? ChannelReadbacks);

    /// <summary>
    /// 一次性读取全部通道（触发值、采集次数、距离、压力、电压、电流、功率、起始/结束位置）。
    /// 保持寄存器通道按 Modbus 地址排序后合并为尽量少的 FC03 批量请求（单批跨度不超过 100 个寄存器）；
    /// 触发地址为线圈时单独走 FC01 读取。
    /// </summary>
    private static async Task<PlcChannelSnapshot> ReadAllChannelsAsync(
        IPlcClient client,
        AcquisitionSettings cfg,
        CancellationToken ct,
        IDictionary<string, PlcChannelReadback>? captured = null)
    {
        var triggerMap = XinjeAddressConverter.Convert(cfg.TriggerAddress, cfg.PlcSeries);
        var isCoilTrigger = triggerMap.Area == ModbusRegisterArea.Coil;

        var triggerValue = 0;
        if (isCoilTrigger)
        {
            var coils = await client.ReadCoilsAsync(cfg.SlaveId, triggerMap.ModbusAddress, 1, ct).ConfigureAwait(false);
            triggerValue = coils[0] ? 1 : 0;
            if (captured is not null)
            {
                captured[PlcReadbackChannelKeys.Trigger] = new PlcChannelReadback(
                    triggerValue,
                    coils[0] ? "线圈 ON" : "线圈 OFF",
                    IsCoil: true);
            }
        }

        var channels = new List<(string Key, ushort Start, ushort Count, PlcDataType Type)>();
        if (!isCoilTrigger)
        {
            channels.Add((
                PlcReadbackChannelKeys.Trigger,
                triggerMap.ModbusAddress,
                XinjeAddressConverter.GetRegisterCount(cfg.TriggerDataType),
                cfg.TriggerDataType));
        }

        channels.Add((PlcReadbackChannelKeys.CycleCount, XinjeAddressConverter.Convert(cfg.CycleCountAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.CycleCountDataType), cfg.CycleCountDataType));
        channels.Add((PlcReadbackChannelKeys.Distance, XinjeAddressConverter.Convert(cfg.DistanceAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.DistanceDataType), cfg.DistanceDataType));
        channels.Add((PlcReadbackChannelKeys.Pressure, XinjeAddressConverter.Convert(cfg.PressureAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.PressureDataType), cfg.PressureDataType));
        channels.Add((PlcReadbackChannelKeys.Voltage, XinjeAddressConverter.Convert(cfg.VoltageAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.VoltageDataType), cfg.VoltageDataType));
        channels.Add((PlcReadbackChannelKeys.Current, XinjeAddressConverter.Convert(cfg.CurrentAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.CurrentDataType), cfg.CurrentDataType));
        channels.Add((PlcReadbackChannelKeys.Power, XinjeAddressConverter.Convert(cfg.PowerAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.PowerDataType), cfg.PowerDataType));
        channels.Add((PlcReadbackChannelKeys.StartPosition, XinjeAddressConverter.Convert(cfg.StartPositionAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.StartPositionDataType), cfg.StartPositionDataType));
        channels.Add((PlcReadbackChannelKeys.EndPosition, XinjeAddressConverter.Convert(cfg.EndPositionAddress, cfg.PlcSeries).ModbusAddress, XinjeAddressConverter.GetRegisterCount(cfg.EndPositionDataType), cfg.EndPositionDataType));

        // Group nearby holding registers into minimal Modbus FC03 reads (max 100 registers per batch)
        var ordered = channels
            .OrderBy(c => c.Start)
            .ToList();

        var registerCache = new Dictionary<ushort, ushort>();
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

            var length = (ushort)(batchEnd - batchStart);
            var regs = await client.ReadHoldingRegistersAsync(cfg.SlaveId, batchStart, length, ct).ConfigureAwait(false);
            for (var k = 0; k < regs.Length; k++)
            {
                registerCache[(ushort)(batchStart + k)] = regs[k];
            }

            idx = j;
        }

        double DecodeChannel(string key)
        {
            var item = ordered.First(x => x.Key == key);
            Span<ushort> buf = stackalloc ushort[item.Count];
            for (var k = 0; k < item.Count; k++)
            {
                buf[k] = registerCache[(ushort)(item.Start + k)];
            }

            var value = RegisterValueDecoder.DecodeAsDouble(buf, item.Type, cfg.ByteOrder);
            if (captured is not null)
            {
                captured[key] = new PlcChannelReadback(value, FormatRegisterWords(buf));
            }

            return value;
        }

        if (!isCoilTrigger)
        {
            triggerValue = (int)Math.Round(DecodeChannel(PlcReadbackChannelKeys.Trigger));
        }

        var rawCycleDouble = DecodeChannel(PlcReadbackChannelKeys.CycleCount);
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

        var distance = (int)Math.Round(DecodeChannel(PlcReadbackChannelKeys.Distance));
        var pressure = (float)DecodeChannel(PlcReadbackChannelKeys.Pressure);
        var voltage = (float)DecodeChannel(PlcReadbackChannelKeys.Voltage);
        var current = (float)DecodeChannel(PlcReadbackChannelKeys.Current);
        var power = (float)DecodeChannel(PlcReadbackChannelKeys.Power);
        var startPosition = (int)Math.Round(DecodeChannel(PlcReadbackChannelKeys.StartPosition));
        var endPosition = (int)Math.Round(DecodeChannel(PlcReadbackChannelKeys.EndPosition));

        var reading = new MeasurementReading(
            RawCycleCount: rawCycleCount,
            Distance: distance,
            Pressure: pressure,
            Voltage: voltage,
            Current: current,
            Power: power,
            StartPosition: startPosition,
            EndPosition: endPosition);

        return new PlcChannelSnapshot(triggerValue, reading, captured);
    }

    private readonly record struct MeasurementReading(
        int RawCycleCount,
        int Distance,
        float Pressure,
        float Voltage,
        float Current,
        float Power,
        int StartPosition,
        int EndPosition);

    private void SetState(AcquisitionState state)
    {
        State = state;
        StateChanged?.Invoke(this, state);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
    }
}
