using System.Diagnostics;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

public sealed class TableSampleGridTests
{
    [Fact]
    public void Interpolate_AlignsPositionAndTimeToExact100msGrid()
    {
        var t0 = new DateTime(2026, 12, 29, 10, 0, 0);
        var left = Sample(index: 1, t0.AddMilliseconds(82), elapsedMs: 82, distance: 41, power: 100f, direction: ForceDirection.Push);
        var right = Sample(index: 2, t0.AddMilliseconds(104), elapsedMs: 104, distance: 52, power: 120f, direction: ForceDirection.Pull);

        var result = TableSampleGrid.Interpolate(left, 82, right, 104, targetMs: 100, roundBaseMs: 1300);

        // 0.50 m/s 匀速：100 ms 处位置应为 50 mm，时间严格落在 1400.0 ms 网格上
        Assert.Equal(50d, result.Distance, 6);
        Assert.Equal(1400.0d, result.CycleElapsedMs, 3);
        Assert.Equal(100.0d, result.ElapsedMs, 1);
        Assert.Equal(t0.AddMilliseconds(100), result.Timestamp);
        Assert.Equal(116.3636f, result.Power, 3);
        // 插值点更靠近右侧样本，方向取右侧（拉）
        Assert.Equal(ForceDirection.Pull, result.ForceDirection);
        Assert.Equal(20d, result.StartPosition);
        Assert.Equal(400d, result.EndPosition);
    }

    [Fact]
    public void Interpolate_UsesNextRoundBracketFor1300msBoundary()
    {
        var t0 = new DateTime(2026, 12, 29, 10, 0, 0);
        var left = Sample(index: 65, t0.AddMilliseconds(1280), elapsedMs: 1280, distance: 640, power: 100f, direction: ForceDirection.Pull);
        // 下一轮首个 20 ms 点折算到上一轮时间轴为 1301 ms
        var nextRoundFirst = Sample(index: 66, t0.AddMilliseconds(1301), elapsedMs: 1301, distance: 650.5, power: 110f, direction: ForceDirection.Pull);

        var result = TableSampleGrid.Interpolate(left, 1280, nextRoundFirst, 1301, targetMs: 1300, roundBaseMs: 0);

        Assert.Equal(650d, result.Distance, 6);
        Assert.Equal(1300.0d, result.CycleElapsedMs, 3);
        Assert.Equal(ForceDirection.Pull, result.ForceDirection);
    }

    [Fact]
    public async Task Acquisition_TimeBasedUniformMotion_ProducesExact100msGridSamples()
    {
        var client = new UniformMotionPlcClient();
        await using var service = new DataAcquisitionService(_ => client);
        var settings = new AcquisitionSettings { IpAddress = "127.0.0.1" };
        var samples = new List<MeasurementSample>();
        var completed = new TaskCompletionSource<AcquisitionSessionCompletedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        service.SampleReceived += (_, sample) =>
        {
            lock (samples)
            {
                samples.Add(sample);
            }
        };
        service.SessionCompleted += (_, e) => completed.TrySetResult(e);

        await service.ConnectAsync(settings);
        service.StartMonitoring();

        var rounds = DataAcquisitionService.SamplesPerRound;
        await WaitUntilAsync(
            () =>
            {
                lock (samples)
                {
                    return samples.Count >= rounds;
                }
            },
            TimeSpan.FromSeconds(10));
        client.SetTrigger(0);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        List<MeasurementSample> round;
        lock (samples)
        {
            Assert.True(samples.Count >= rounds);
            // 停止时可能已补交当前半轮中到达的网格点（仍落在 100 ms 网格上），不要求总数是 13 的整数倍
            Assert.All(samples, s => Assert.Equal(0d, s.CycleElapsedMs % 100d, 2));
            round = samples.Take(rounds).ToList();
        }

        // 13 个表格点时间严格落在 100 / 200 / ... / 1300 ms 网格上（每轮第 13 点不再停在 1280 ms）
        for (var i = 0; i < rounds; i++)
        {
            Assert.Equal((i + 1) * 100d, round[i].CycleElapsedMs, 2);
        }

        // 0.50 m/s 匀速运动下每 100 ms 位置增量应约 50 mm，整段反算速度应保持在 0.50 ± 0.02 m/s 内
        for (var i = 1; i < rounds; i++)
        {
            Assert.InRange(round[i].Distance - round[i - 1].Distance, 45d, 55d);
        }

        // mm/ms == m/s
        var speed = (round[^1].Distance - round[0].Distance) /
                    (round[^1].CycleElapsedMs - round[0].CycleElapsedMs);
        Assert.InRange(speed, 0.48d, 0.52d);
    }

    [Fact]
    public void FilterIsolatedPositionSpikes_RemovesLeadingStaleEndPosition()
    {
        var t0 = new DateTime(2026, 12, 29, 10, 0, 0);
        // 第 5 周期现场数据：轮首被塞入上一段末端 591.2 mm，随后 2.4 / 48.1 / 98.3 mm 正常递增
        var distances = new[] { 591.2, 2.4, 48.1, 98.3, 148.1 };
        var samples = distances
            .Select((d, i) => Sample(i + 1, t0.AddMilliseconds(100 * (i + 1)), 100 * (i + 1), d, 0f, ForceDirection.Pull))
            .ToList();

        var result = DataAcquisitionService.FilterIsolatedPositionSpikes(samples);

        Assert.Equal(4, result.Count);
        Assert.DoesNotContain(result, s => Math.Abs(s.Distance - 591.2) < 0.01);
        Assert.Equal(2.4, result[0].Distance, 3);
    }

    [Fact]
    public void FilterIsolatedPositionSpikes_KeepsNormalRoundGridUnchanged()
    {
        var t0 = new DateTime(2026, 12, 29, 10, 0, 0);
        var samples = Enumerable.Range(0, DataAcquisitionService.SamplesPerRound)
            .Select(i => Sample(i + 1, t0.AddMilliseconds(100 * (i + 1)), 100 * (i + 1), 0.7 + 50 * i, 0f, ForceDirection.Pull))
            .ToList();

        var result = DataAcquisitionService.FilterIsolatedPositionSpikes(samples);

        Assert.Equal(samples.Count, result.Count);
        for (var i = 0; i < samples.Count; i++)
        {
            Assert.Equal(samples[i].Distance, result[i].Distance, 6);
        }
    }

    private static MeasurementSample Sample(
        long index,
        DateTime timestamp,
        double elapsedMs,
        double distance,
        float power,
        ForceDirection direction) =>
        new(
            index,
            timestamp,
            elapsedMs,
            TriggerValue: 1,
            Distance: distance,
            Pressure: 120f,
            Voltage: 220f,
            Current: 8f,
            Power: power,
            CycleNumber: 1,
            CycleElapsedMs: elapsedMs,
            ScaleWeight: 0f,
            StartPosition: 20,
            EndPosition: 400,
            ForceDirection: direction);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("等待条件超时。");
    }

    /// <summary>距离按真实时间以 0.5 mm/ms（= 0.50 m/s）匀速递增的测试 PLC。</summary>
    private sealed class UniformMotionPlcClient : IPlcClient
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private volatile int _trigger = 1;

        public bool IsConnected { get; private set; }

        public void SetTrigger(int value) => _trigger = value;

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            _clock.Restart();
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

            var distance = 0.5d * _clock.Elapsed.TotalMilliseconds;
            WriteInt32(3000, 1);
            WriteInt32(3002, _trigger);
            WriteInt32(3004, (int)Math.Round(distance));
            WriteFloat(3006, 120f);
            WriteFloat(3008, 220f);
            WriteFloat(3010, 8.5f);
            WriteFloat(3012, 1.87f);
            // 本用例验证 100 ms 网格插值；不配置有效区间，计时仍由触发信号控制
            WriteInt32(3016, 0);
            WriteInt32(3018, 0);
            WriteInt32(3034, ForceDirectionExtensions.PushPlcValue);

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
