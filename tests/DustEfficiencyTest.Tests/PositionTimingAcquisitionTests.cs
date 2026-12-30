using System.Diagnostics;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

public sealed class PositionTimingAcquisitionTests
{
    [Fact]
    public async Task Acquisition_UsesStartEndPositionsToRestartTimingForEachTraverse()
    {
        // 0.50 m/s 往返：0 -> 1100 -> 0 mm；有效区间 200~900 mm，每个单程 1400 ms。
        var client = new ReciprocatingPlcClient();
        await using var service = new DataAcquisitionService(_ => client);
        var settings = new AcquisitionSettings { IpAddress = "127.0.0.1" };
        var samples = new List<MeasurementSample>();

        service.SampleReceived += (_, sample) =>
        {
            lock (samples)
            {
                samples.Add(sample);
            }
        };

        await service.ConnectAsync(settings);
        service.StartMonitoring();

        var rounds = DataAcquisitionService.SamplesPerRound;
        await WaitUntilAsync(
            () =>
            {
                lock (samples)
                {
                    return samples.Count >= rounds * 2 + 2;
                }
            },
            TimeSpan.FromSeconds(15));
        client.SetTrigger(0);

        List<MeasurementSample> snapshot;
        lock (samples)
        {
            snapshot = samples.ToList();
        }

        // 按时间归零切分两个单程（每个单程可能多出 1400 ms 的边界点）
        var breaks = new List<int> { 0 };
        for (var i = 1; i < snapshot.Count; i++)
        {
            if (snapshot[i].CycleElapsedMs < snapshot[i - 1].CycleElapsedMs)
            {
                breaks.Add(i);
            }
        }

        Assert.True(breaks.Count >= 2, "应至少出现一次单程计时归零");
        var first = snapshot.GetRange(breaks[0], breaks[1] - breaks[0]);
        var second = snapshot.GetRange(breaks[1], snapshot.Count - breaks[1]);

        // 第一段（200 -> 900）：100 ms 约 250 mm，末点约 850~900 mm
        Assert.Equal(100d, first[0].CycleElapsedMs, 1);
        Assert.InRange(first[0].Distance, 235d, 265d);
        Assert.InRange(first[^1].CycleElapsedMs, 1300d, 1400d);
        Assert.InRange(first[^1].Distance, 835d, 905d);

        // 第二段（900 -> 200）：时间重新从 100 ms 开始，位置从 850 mm 递降到 250 mm
        Assert.Equal(100d, second[0].CycleElapsedMs, 1);
        Assert.InRange(second[0].Distance, 835d, 865d);
        Assert.Equal(1300d, second[rounds - 1].CycleElapsedMs, 1);
        Assert.InRange(second[rounds - 1].Distance, 235d, 265d);
        Assert.All(snapshot, s => Assert.True(s.IsInPositionRange));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed >= timeout)
            {
                throw new TimeoutException("等待条件超时。");
            }

            await Task.Delay(20);
        }
    }

    private sealed class ReciprocatingPlcClient : IPlcClient
    {
        private const double SpeedMmPerMs = 0.5d;
        private const double MaxDistanceMm = 1100d;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _trigger = 1;

        public bool IsConnected { get; private set; }

        public void SetTrigger(int value) => _trigger = value;

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync()
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public Task<ushort[]> ReadHoldingRegistersAsync(
            byte slaveId,
            ushort startAddress,
            ushort numberOfPoints,
            CancellationToken cancellationToken = default)
        {
            var result = new ushort[numberOfPoints];

            void SetReg(int regAddr, ushort val)
            {
                var offset = regAddr - startAddress;
                if (offset >= 0 && offset < numberOfPoints)
                {
                    result[offset] = val;
                }
            }

            void WriteInt32(int regAddr, int val)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeInt32(val, ByteOrder32.CDAB);
                SetReg(regAddr, r0);
                SetReg(regAddr + 1, r1);
            }

            void WriteFloat(int regAddr, float val)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeFloat32(val, ByteOrder32.CDAB);
                SetReg(regAddr, r0);
                SetReg(regAddr + 1, r1);
            }

            var elapsedMs = _clock.Elapsed.TotalMilliseconds;
            var halfPeriodMs = MaxDistanceMm / SpeedMmPerMs;
            var phase = elapsedMs % (halfPeriodMs * 2);
            var distance = phase <= halfPeriodMs
                ? phase * SpeedMmPerMs
                : (halfPeriodMs * 2 - phase) * SpeedMmPerMs;
            var direction = phase <= halfPeriodMs
                ? ForceDirectionExtensions.PushPlcValue
                : ForceDirectionExtensions.PullPlcValue;

            WriteInt32(3000, 1);
            WriteInt32(3002, _trigger);
            WriteInt32(3004, (int)Math.Round(distance));
            WriteFloat(3006, 120f);
            WriteFloat(3008, 220f);
            WriteFloat(3010, 8.5f);
            WriteFloat(3012, 1.87f);
            WriteInt32(3016, 200);
            WriteInt32(3018, 900);
            WriteInt32(3034, direction);
            return Task.FromResult(result);
        }

        public Task<bool[]> ReadCoilsAsync(
            byte slaveId,
            ushort startAddress,
            ushort numberOfPoints,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new bool[numberOfPoints]);

        public Task WriteSingleRegisterAsync(
            byte slaveId,
            ushort registerAddress,
            ushort value,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
