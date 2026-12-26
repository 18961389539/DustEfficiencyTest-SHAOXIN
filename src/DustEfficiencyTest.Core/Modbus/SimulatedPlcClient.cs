using System.Collections.Concurrent;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Modbus;

/// <summary>
/// Built-in Xinje PLC register simulator for offline debugging and UI demonstration.
/// Dynamically updates configured registers when trigger is 1.
/// </summary>
public sealed class SimulatedPlcClient : IPlcClient
{
    private readonly ConcurrentDictionary<ushort, ushort> _holdingRegisters = new();
    private readonly ConcurrentDictionary<ushort, bool> _coils = new();
    private readonly Random _random = new();
    private int _step;
    private int _cycleCount = 1;
    private bool _autoSweepActive;
    private int _autoSweepTargetCycles = 3;
    private AcquisitionSettings _settings = new();

    public bool IsConnected { get; private set; }

    public void UpdateSettings(AcquisitionSettings settings)
    {
        _settings = settings.Clone();
        if (IsConnected)
        {
            SetCycleCount(_cycleCount);
        }
    }

    public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
    {
        IsConnected = true;
        _step = 0;
        _cycleCount = 1;
        _autoSweepActive = false;
        SetTrigger(0);
        SetCycleCount(_cycleCount);
        WriteCurrentSimulatedValues(0);
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        _autoSweepActive = false;
        IsConnected = false;
        return Task.CompletedTask;
    }

    public void StartAutoSweep(int totalCycles = 3)
    {
        if (totalCycles < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(totalCycles), "自动仿真次数必须大于 0。");
        }

        _autoSweepTargetCycles = totalCycles;
        _autoSweepActive = true;
        SetCycleCount(1);
        SetTrigger(1);
        WriteCurrentSimulatedValues(0);
    }

    public void StopAutoSweep()
    {
        _autoSweepActive = false;
    }

    public void SetTrigger(ushort value)
    {
        if (value == 0)
        {
            _autoSweepActive = false;
        }

        if (XinjeAddressConverter.TryConvert(_settings.TriggerAddress, _settings.PlcSeries, out var map, out _) && map is not null)
        {
            if (map.Area == ModbusRegisterArea.Coil)
            {
                _coils[map.ModbusAddress] = value != 0;
            }
            else
            {
                WriteTypedValue(_settings.TriggerAddress, _settings.TriggerDataType, value);
            }
        }

        if (value == 1)
        {
            _step = 0;
        }
    }

    public void SetCycleCount(int cycleCount)
    {
        if (cycleCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cycleCount), "模拟PLC的采集次数不能为负数。");
        }

        _cycleCount = cycleCount;
        _step = 0;
        WriteTypedValue(_settings.CycleCountAddress, _settings.CycleCountDataType, cycleCount);
    }

    public Task<ushort[]> ReadHoldingRegistersAsync(
        byte slaveId,
        ushort startAddress,
        ushort numberOfPoints,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("模拟PLC未连接。");
        }

        AdvanceIfTriggered(startAddress, numberOfPoints);

        var result = new ushort[numberOfPoints];
        for (var i = 0; i < numberOfPoints; i++)
        {
            result[i] = _holdingRegisters.GetValueOrDefault((ushort)(startAddress + i), (ushort)0);
        }

        return Task.FromResult(result);
    }

    public Task<bool[]> ReadCoilsAsync(
        byte slaveId,
        ushort startAddress,
        ushort numberOfPoints,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("模拟PLC未连接。");
        }

        var result = new bool[numberOfPoints];
        for (var i = 0; i < numberOfPoints; i++)
        {
            result[i] = _coils.GetValueOrDefault((ushort)(startAddress + i), false);
        }

        return Task.FromResult(result);
    }

    public Task WriteSingleRegisterAsync(
        byte slaveId,
        ushort registerAddress,
        ushort value,
        CancellationToken cancellationToken = default)
    {
        _holdingRegisters[registerAddress] = value;
        return Task.CompletedTask;
    }

    private void AdvanceIfTriggered(ushort startAddress, ushort numberOfPoints)
    {
        if (!XinjeAddressConverter.TryConvert(_settings.DistanceAddress, _settings.PlcSeries, out var distMap, out _) || distMap is null)
        {
            return;
        }

        // Only advance simulation once per cycle when the distance register is read.
        if (distMap.ModbusAddress < startAddress || distMap.ModbusAddress >= startAddress + numberOfPoints)
        {
            return;
        }

        _step++;
        var positionScale = PositionValueFormat.ScaleFactor(_settings.PositionDecimalPlaces);
        var distance = _step * 20 * positionScale;
        if (_autoSweepActive && distance > 460 * positionScale)
        {
            if (_cycleCount < _autoSweepTargetCycles)
            {
                _cycleCount++;
                _step = 0;
                WriteTypedValue(_settings.CycleCountAddress, _settings.CycleCountDataType, _cycleCount);
                WriteCurrentSimulatedValues(0);
                return;
            }

            SetTrigger(0);
            return;
        }

        WriteCurrentSimulatedValues(_step);
    }

    private void WriteCurrentSimulatedValues(int step)
    {
        var positionScale = PositionValueFormat.ScaleFactor(_settings.PositionDecimalPlaces);
        var distance = step * 20 * positionScale; // 0, 20, 40, ... mm（按定点小数写入原始寄存器）
        const int startPosition = 20;
        const int endPosition = 440;
        var phase = step * 0.22;
        var cycleOffset = (_cycleCount - 1) * 6.5;
        var noise = (_random.NextDouble() - 0.5) * 0.8;

        // Distinct dust collector curves across cycles versus distance
        var pressure = (float)(125.0 - cycleOffset * 0.8 + 42.0 * Math.Sin(phase + _cycleCount * 0.25) + 0.08 * distance + noise * 2.0);
        var voltage = (float)(220.0 + 16.0 * Math.Cos(phase * 0.8 + _cycleCount * 0.15) + cycleOffset * 0.3 + noise);
        var current = (float)(8.5 + 2.8 * Math.Sin(phase * 0.6 + 0.4) + 0.002 * distance + (_cycleCount - 1) * 0.25 + noise * 0.2);
        var power = (float)(voltage * current * 0.92 / 1000.0); // kW

        WriteTypedValue(_settings.DistanceAddress, _settings.DistanceDataType, distance);
        WriteTypedValue(_settings.PressureAddress, _settings.PressureDataType, pressure);
        WriteTypedValue(_settings.VoltageAddress, _settings.VoltageDataType, voltage);
        WriteTypedValue(_settings.CurrentAddress, _settings.CurrentDataType, current);
        WriteTypedValue(_settings.PowerAddress, _settings.PowerDataType, power);
        WriteTypedValue(_settings.StartPositionAddress, _settings.StartPositionDataType, startPosition * positionScale);
        WriteTypedValue(_settings.EndPositionAddress, _settings.EndPositionDataType, endPosition * positionScale);
        // 以有效区间的中点为界模拟方向切换：前半段为推力 (1)，后半段为拉力 (2)。
        var direction = distance <= (startPosition + endPosition) / 2.0 * positionScale
            ? ForceDirectionExtensions.PushPlcValue
            : ForceDirectionExtensions.PullPlcValue;
        WriteTypedValue(_settings.ForceDirectionAddress, _settings.ForceDirectionDataType, direction);

        var ashSpreadScale = PositionValueFormat.ScaleFactor(_settings.AshSpreadDecimalPlaces);
        var ashPressScale = PositionValueFormat.ScaleFactor(_settings.AshPressDecimalPlaces);
        WriteTypedValue(_settings.AshSpreadStartAddress, _settings.AshSpreadStartDataType, 100 * ashSpreadScale);
        WriteTypedValue(_settings.AshSpreadEndAddress, _settings.AshSpreadEndDataType, 200 * ashSpreadScale);
        WriteTypedValue(_settings.AshPressStartAddress, _settings.AshPressStartDataType, 400 * ashPressScale);
        WriteTypedValue(_settings.AshPressEndAddress, _settings.AshPressEndDataType, 450 * ashPressScale);
        WriteTypedValue(_settings.AshSpreadCountAddress, _settings.AshSpreadCountDataType, 2);
        WriteTypedValue(_settings.AshPressCountAddress, _settings.AshPressCountDataType, 3);
    }

    private void WriteTypedValue(string address, PlcDataType dataType, double value)
    {
        if (!XinjeAddressConverter.TryConvert(address, _settings.PlcSeries, out var map, out _) || map is null)
        {
            return;
        }

        switch (dataType)
        {
            case PlcDataType.Int16:
                _holdingRegisters[map.ModbusAddress] = unchecked((ushort)(short)Math.Round(value));
                break;
            case PlcDataType.UInt16:
                _holdingRegisters[map.ModbusAddress] = (ushort)Math.Clamp(Math.Round(value), 0, ushort.MaxValue);
                break;
            case PlcDataType.Int32:
            case PlcDataType.UInt32:
            {
                var (r0, r1) = RegisterValueDecoder.EncodeInt32((int)Math.Round(value), _settings.ByteOrder);
                _holdingRegisters[map.ModbusAddress] = r0;
                _holdingRegisters[(ushort)(map.ModbusAddress + 1)] = r1;
                break;
            }
            case PlcDataType.Float32:
            {
                var (r0, r1) = RegisterValueDecoder.EncodeFloat32((float)value, _settings.ByteOrder);
                _holdingRegisters[map.ModbusAddress] = r0;
                _holdingRegisters[(ushort)(map.ModbusAddress + 1)] = r1;
                break;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }
}
