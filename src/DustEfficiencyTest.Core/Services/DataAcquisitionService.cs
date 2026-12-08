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

public sealed record PlcReadbackResult(
    int TriggerValue,
    int CycleCount,
    int Distance,
    float Pressure,
    float Voltage,
    float Current,
    float Power,
    float ScaleWeight);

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
        if (settings.Port is < 1 or > 65535)
        {
            throw new ArgumentException("PLC端口号必须在 1~65535 之间。");
        }
        if (settings.SlaveId is < 1 or > 247)
        {
            throw new ArgumentException("PLC从站号必须在 1~247 之间。");
        }
        if (settings.SampleIntervalMs is < 20 or > 60000)
        {
            throw new ArgumentException("采集时间间隔必须在 20ms ~ 60000ms 之间。");
        }

        _ = XinjeAddressConverter.Convert(settings.TriggerAddress, settings.PlcSeries);
        ValidateHoldingRegisterChannel("采集次数", settings.CycleCountAddress, settings.PlcSeries);
        if (settings.CycleCountDataType == PlcDataType.Float32)
        {
            throw new ArgumentException("采集次数的数据类型必须为整数类型。");
        }
        ValidateHoldingRegisterChannel("距离", settings.DistanceAddress, settings.PlcSeries);
        ValidateHoldingRegisterChannel("压力", settings.PressureAddress, settings.PlcSeries);
        ValidateHoldingRegisterChannel("电压", settings.VoltageAddress, settings.PlcSeries);
        ValidateHoldingRegisterChannel("电流", settings.CurrentAddress, settings.PlcSeries);
        ValidateHoldingRegisterChannel("功率", settings.PowerAddress, settings.PlcSeries);
        ValidateHoldingRegisterChannel("电子秤", settings.ScaleAddress, settings.PlcSeries);
        ValidateHoldingRegisterChannel("采集起始位置", settings.StartPositionAddress, settings.PlcSeries);
        ValidateHoldingRegisterChannel("采集结束位置", settings.EndPositionAddress, settings.PlcSeries);
        ValidateOptionalHoldingRegisterChannel("灰尘称重", settings.DustWeightAddress, settings.PlcSeries);
        ValidateOptionalHoldingRegisterChannel("尘桶净重称重", settings.BinEmptyWeightAddress, settings.PlcSeries);
        ValidateOptionalHoldingRegisterChannel("尘桶吸尘后称重", settings.BinAfterWeightAddress, settings.PlcSeries);
    }

    private static void ValidateOptionalHoldingRegisterChannel(string name, string? address, XinjePlcSeries series)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        ValidateHoldingRegisterChannel(name, address, series);
    }

    private static void ValidateHoldingRegisterChannel(string name, string address, XinjePlcSeries series)
    {
        var map = XinjeAddressConverter.Convert(address, series);
        if (map.Area != ModbusRegisterArea.HoldingRegister)
        {
            throw new ArgumentException($"{name}地址({address})必须是寄存器地址(如 D500、HD0)。");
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

    public async Task<float> ReadWeightChannelAsync(
        string? channelAddress,
        PlcDataType channelDataType,
        CancellationToken cancellationToken = default)
    {
        var client = _activeClient;
        if (client is null || !client.IsConnected)
        {
            throw new InvalidOperationException("PLC 尚未连接，无法读取称重数据。");
        }

        var cfg = CurrentSettings;
        var useCustomAddress = !string.IsNullOrWhiteSpace(channelAddress);
        var address = useCustomAddress ? channelAddress!.Trim() : cfg.ScaleAddress;
        var dataType = useCustomAddress ? channelDataType : cfg.ScaleDataType;
        var map = XinjeAddressConverter.Convert(address, cfg.PlcSeries);
        if (map.Area != ModbusRegisterArea.HoldingRegister)
        {
            throw new InvalidOperationException($"称重地址({address})必须是寄存器地址。");
        }

        var count = XinjeAddressConverter.GetRegisterCount(dataType);
        var regs = await client.ReadHoldingRegistersAsync(cfg.SlaveId, map.ModbusAddress, count, cancellationToken)
            .ConfigureAwait(false);
        var value = RegisterValueDecoder.DecodeAsDouble(regs, dataType, cfg.ByteOrder);
        return (float)Math.Round(value, 2);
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

        var trigger = await ReadTriggerAsync(client, settings, cancellationToken).ConfigureAwait(false);
        var reading = await ReadMeasurementReadingAsync(client, settings, cancellationToken).ConfigureAwait(false);
        return new PlcReadbackResult(
            trigger,
            Math.Max(1, reading.RawCycleCount),
            reading.Distance,
            reading.Pressure,
            reading.Voltage,
            reading.Current,
            reading.Power,
            reading.ScaleWeight);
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
                    }

                    var triggerValue = await ReadTriggerAsync(client, cfg, ct).ConfigureAwait(false);
                    TriggerValueUpdated?.Invoke(this, triggerValue);

                    if (!cycleActive && triggerValue == cfg.TriggerStartValue)
                    {
                        var rawCycle = await ReadCycleCountAsync(client, cfg, ct).ConfigureAwait(false);
                        var effectiveCycle = rawCycle <= 0 ? 1 : rawCycle;

                        if (!hasExistingSession || effectiveCycle <= lastEffectiveCycle)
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

                    if (cycleActive)
                    {
                        var reading = await ReadMeasurementReadingAsync(client, cfg, ct).ConfigureAwait(false);
                        var effectiveCycle = reading.RawCycleCount <= 0 ? 1 : reading.RawCycleCount;

                        if (effectiveCycle > lastEffectiveCycle)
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
                        else if (effectiveCycle < lastEffectiveCycle)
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
                            ScaleWeight: reading.ScaleWeight,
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

    private static async Task<int> ReadTriggerAsync(IPlcClient client, AcquisitionSettings cfg, CancellationToken ct)
    {
        var map = XinjeAddressConverter.Convert(cfg.TriggerAddress, cfg.PlcSeries);
        if (map.Area == ModbusRegisterArea.Coil)
        {
            var coils = await client.ReadCoilsAsync(cfg.SlaveId, map.ModbusAddress, 1, ct).ConfigureAwait(false);
            return coils[0] ? 1 : 0;
        }

        var count = XinjeAddressConverter.GetRegisterCount(cfg.TriggerDataType);
        var regs = await client.ReadHoldingRegistersAsync(cfg.SlaveId, map.ModbusAddress, count, ct).ConfigureAwait(false);
        return (int)Math.Round(RegisterValueDecoder.DecodeAsDouble(regs, cfg.TriggerDataType, cfg.ByteOrder));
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

    private static async Task<int> ReadCycleCountAsync(
        IPlcClient client,
        AcquisitionSettings cfg,
        CancellationToken ct)
    {
        var map = XinjeAddressConverter.Convert(cfg.CycleCountAddress, cfg.PlcSeries);
        var registerCount = XinjeAddressConverter.GetRegisterCount(cfg.CycleCountDataType);
        var regs = await client.ReadHoldingRegistersAsync(
            cfg.SlaveId,
            map.ModbusAddress,
            registerCount,
            ct).ConfigureAwait(false);
        var rawValue = RegisterValueDecoder.DecodeAsDouble(regs, cfg.CycleCountDataType, cfg.ByteOrder);

        if (!double.IsFinite(rawValue) || rawValue < 0 || rawValue > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"采集次数地址 {cfg.CycleCountAddress} 的值必须为非负整数，当前读取值为 {rawValue}。");
        }

        var rounded = (int)Math.Round(rawValue);
        if (Math.Abs(rawValue - rounded) > double.Epsilon)
        {
            throw new InvalidOperationException(
                $"采集次数地址 {cfg.CycleCountAddress} 必须返回整数，当前读取值为 {rawValue}。");
        }

        return rounded;
    }

    private readonly record struct MeasurementReading(
        int RawCycleCount,
        int Distance,
        float Pressure,
        float Voltage,
        float Current,
        float Power,
        float ScaleWeight,
        int StartPosition,
        int EndPosition);

    private static async Task<MeasurementReading> ReadMeasurementReadingAsync(
        IPlcClient client,
        AcquisitionSettings cfg,
        CancellationToken ct)
    {
        var channels = new[]
        {
            (Key: "CycleCount", Map: XinjeAddressConverter.Convert(cfg.CycleCountAddress, cfg.PlcSeries), Type: cfg.CycleCountDataType),
            (Key: "Distance", Map: XinjeAddressConverter.Convert(cfg.DistanceAddress, cfg.PlcSeries), Type: cfg.DistanceDataType),
            (Key: "Pressure", Map: XinjeAddressConverter.Convert(cfg.PressureAddress, cfg.PlcSeries), Type: cfg.PressureDataType),
            (Key: "Voltage", Map: XinjeAddressConverter.Convert(cfg.VoltageAddress, cfg.PlcSeries), Type: cfg.VoltageDataType),
            (Key: "Current", Map: XinjeAddressConverter.Convert(cfg.CurrentAddress, cfg.PlcSeries), Type: cfg.CurrentDataType),
            (Key: "Power", Map: XinjeAddressConverter.Convert(cfg.PowerAddress, cfg.PlcSeries), Type: cfg.PowerDataType),
            (Key: "Scale", Map: XinjeAddressConverter.Convert(cfg.ScaleAddress, cfg.PlcSeries), Type: cfg.ScaleDataType),
            (Key: "StartPosition", Map: XinjeAddressConverter.Convert(cfg.StartPositionAddress, cfg.PlcSeries), Type: cfg.StartPositionDataType),
            (Key: "EndPosition", Map: XinjeAddressConverter.Convert(cfg.EndPositionAddress, cfg.PlcSeries), Type: cfg.EndPositionDataType)
        };

        // Group nearby holding registers into minimal Modbus FC03 reads (max 100 registers per batch)
        var ordered = channels
            .Select(c => (c.Key, Start: c.Map.ModbusAddress, Count: XinjeAddressConverter.GetRegisterCount(c.Type), c.Type))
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
                if (nextEnd - batchStart <= 100)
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
            return RegisterValueDecoder.DecodeAsDouble(buf, item.Type, cfg.ByteOrder);
        }

        var rawCycleDouble = DecodeChannel("CycleCount");
        if (!double.IsFinite(rawCycleDouble) || rawCycleDouble < 0 || rawCycleDouble > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"采集次数地址 {cfg.CycleCountAddress} 的值必须为非负整数，当前读取值为 {rawCycleDouble}。");
        }

        var rawCycleCount = (int)Math.Round(rawCycleDouble);
        var distance = (int)Math.Round(DecodeChannel("Distance"));
        var pressure = (float)DecodeChannel("Pressure");
        var voltage = (float)DecodeChannel("Voltage");
        var current = (float)DecodeChannel("Current");
        var power = (float)DecodeChannel("Power");
        var scaleWeight = (float)DecodeChannel("Scale");
        var startPosition = (int)Math.Round(DecodeChannel("StartPosition"));
        var endPosition = (int)Math.Round(DecodeChannel("EndPosition"));

        return new MeasurementReading(
            RawCycleCount: rawCycleCount,
            Distance: distance,
            Pressure: pressure,
            Voltage: voltage,
            Current: current,
            Power: power,
            ScaleWeight: scaleWeight,
            StartPosition: startPosition,
            EndPosition: endPosition);
    }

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
