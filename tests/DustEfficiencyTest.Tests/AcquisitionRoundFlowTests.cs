using System.Diagnostics;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

public sealed class AcquisitionRoundFlowTests
{
    [Fact]
    public async Task Acquisition_PublishesCompleteRounds_AndCommitsReachedGridOnStop()
    {
        var client = new RoundFlowPlcClient();
        await using var service = new DataAcquisitionService(_ => client);
        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1"
        };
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
        var clock = Stopwatch.StartNew();
        service.StartMonitoring();

        var rounds = DataAcquisitionService.SamplesPerRound;
        await WaitUntilAsync(
            () =>
            {
                lock (samples)
                {
                    return samples.Count >= rounds * 2;
                }
            },
            TimeSpan.FromSeconds(20));

        // 固定 20ms 采样 / 100ms 表格网格：两轮 1300ms 至少需要约 2.6 秒
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(2300));

        List<MeasurementSample> snapshot;
        lock (samples)
        {
            snapshot = samples.ToList();
        }

        // 每轮采满 13 点一次性发布：同一周期内轮次合并，周期号不变、序号连续
        Assert.All(snapshot, s => Assert.Equal(1, s.CycleNumber));
        Assert.Equal(1, snapshot[0].SampleIndex);
        Assert.Equal(rounds, snapshot[rounds - 1].SampleIndex);
        Assert.Equal(rounds + 1, snapshot[rounds].SampleIndex);

        // 一轮内的点对应 100ms → 1300ms 的采样时刻（约 100ms 间隔、总跨度约 1200ms；并行测试负载下放宽断言）
        Assert.InRange(snapshot[0].ElapsedMs, 0d, 3000d);
        Assert.InRange(snapshot[rounds - 1].ElapsedMs - snapshot[0].ElapsedMs, 900d, 6000d);
        for (var i = 1; i < rounds; i++)
        {
            Assert.True(snapshot[i].ElapsedMs >= snapshot[i - 1].ElapsedMs);
        }

        // 启动信号=0（测试正常收尾）：当前未满 1300ms 轮次里已经到达的 100ms 网格点必须提交，
        // 只丢弃尚未到达的尾部网格点，不能把整轮都丢掉
        await Task.Delay(350);
        client.SetTrigger(0);
        var done = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (samples)
        {
            Assert.Equal(done.SampleCount, samples.Count);
            // 停止时只补交当前半轮中已到达的网格点（最多 4 个），而不是整轮清空
            var committedPartial = samples.Count - rounds * 2;
            Assert.InRange(committedPartial, 1, 4);
            // 这些点仍属于当前 PLC 周期（周期 1），时间严格落在 2700 / 2800 / ... 网格上
            var partial = samples.TakeLast(committedPartial).ToList();
            Assert.All(partial, s => Assert.Equal(1, s.CycleNumber));
            for (var i = 0; i < partial.Count; i++)
            {
                Assert.Equal(2700d + i * 100d, partial[i].CycleElapsedMs, 2);
            }
        }
    }

    [Fact]
    public async Task Acquisition_FinalCycleStop_KeepsPlcCycleNumberAttribution()
    {
        // PLC 周期 1 运行 1500ms 后切到周期 2，周期 2 走完一整轮并进入半轮时拉低启动信号正常收尾。
        // 断言：PLC 读取周期=1 的数据全部落在周期 1、周期=2 的数据全部落在周期 2，
        // 且最后一个周期停止信号后已到达的半轮网格点仍归属周期 2，不丢失也不串周期。
        var client = new TwoCyclePlcClient();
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
                    return samples.Any(s => s.CycleNumber == 2);
                }
            },
            TimeSpan.FromSeconds(15));

        // 等到周期 2 进入下一轮并采到半轮网格点后停止（使周期 2 的尾部只可能靠 stop 分支提交）
        await Task.Delay(450);
        client.SetTrigger(0);
        var done = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        List<MeasurementSample> snapshot;
        lock (samples)
        {
            snapshot = samples.ToList();
        }

        Assert.Equal(done.SampleCount, snapshot.Count);
        Assert.Contains(snapshot, s => s.CycleNumber == 1);
        Assert.Contains(snapshot, s => s.CycleNumber == 2);

        // 测试 PLC 的距离编码为 cycle * 1000 + 周期内流逝 * 0.2 mm：
        // 插值不跨周期，因此每个落库样本的距离区间必须与它标注的周期号一致
        Assert.All(snapshot, s =>
        {
            Assert.InRange(s.CycleNumber, 1, 2);
            Assert.True(s.Distance >= s.CycleNumber * 1000d && s.Distance < (s.CycleNumber + 1) * 1000d,
                $"cycle={s.CycleNumber}, elapsedMs={s.CycleElapsedMs}, distance={s.Distance}");
        });

        var cycle1 = snapshot.Where(s => s.CycleNumber == 1).ToList();
        var cycle2 = snapshot.Where(s => s.CycleNumber == 2).ToList();

        // 周期 1：完整轮次 + 周期递增时提交的已到达半轮网格点（1400 起），之后不再出现周期 1 数据
        Assert.True(cycle1.Count >= rounds + 1);
        for (var i = 0; i < cycle1.Count; i++)
        {
            Assert.Equal((i + 1) * 100d, cycle1[i].CycleElapsedMs, 2);
        }

        Assert.True(cycle1[^1].CycleElapsedMs >= 1400d && cycle1[^1].CycleElapsedMs < 2500d);

        // 周期 2：完整一轮 100..1300 + 触发结束时提交的已到达半轮网格点（1400 起）
        Assert.True(cycle2.Count >= rounds + 1);
        for (var i = 0; i < cycle2.Count; i++)
        {
            Assert.Equal((i + 1) * 100d, cycle2[i].CycleElapsedMs, 2);
        }

        Assert.True(cycle2[^1].CycleElapsedMs >= 1400d);
    }

    [Fact]
    public async Task Acquisition_SubscriberException_DoesNotTurnIntoErrorState()
    {
        var client = new RoundFlowPlcClient();
        await using var service = new DataAcquisitionService(_ => client);
        var settings = new AcquisitionSettings { IpAddress = "127.0.0.1" };
        var errors = new List<string>();
        var states = new List<AcquisitionState>();
        var firstSample = new TaskCompletionSource<MeasurementSample>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        service.StateChanged += (_, state) =>
        {
            lock (states)
            {
                states.Add(state);
            }
        };
        // 模拟 UI 订阅者在采集线程上抛异常（例如跨线程修改绑定集合）。
        service.SessionStarted += (_, _) => throw new InvalidOperationException("模拟 UI 回调异常");
        service.TriggerValueUpdated += (_, _) => throw new InvalidOperationException("模拟 UI 回调异常");
        service.SampleReceived += (_, sample) => firstSample.TrySetResult(sample);
        service.ErrorOccurred += (_, message) =>
        {
            lock (errors)
            {
                errors.Add(message);
            }
        };

        await service.ConnectAsync(settings);
        service.StartMonitoring();

        await firstSample.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AcquisitionState.Acquiring, service.State);
        lock (errors)
        {
            Assert.Empty(errors);
        }

        lock (states)
        {
            Assert.DoesNotContain(AcquisitionState.Error, states);
        }

        await service.DisconnectAsync();
    }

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

    private sealed class RoundFlowPlcClient : IPlcClient
    {
        private volatile int _trigger = 1;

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

            WriteInt32(3000, 1); // 采集次数（周期号）保持 1
            WriteInt32(3002, _trigger); // 启动信号
            WriteInt32(3004, 100); // 距离
            WriteFloat(3006, 120f);
            WriteFloat(3008, 220f);
            WriteFloat(3010, 8.5f);
            WriteFloat(3012, 1.87f);
            WriteInt32(3016, 20);
            WriteInt32(3018, 400);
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

    /// <summary>
    /// 前 2000 ms 周期计数=1，之后周期计数=2；距离编码为 cycle*1000 + 周期内流逝*0.2 mm，
    /// 用于验证落库样本的周期号严格跟随 PLC 读取到的周期计数。
    /// </summary>
    private sealed class TwoCyclePlcClient : IPlcClient
    {
        private const long Cycle1DurationMs = 2000;
        private readonly Stopwatch _clock = new();
        private volatile int _trigger = 1;
        private bool _clockStarted;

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

            // 第一次轮询（触发上升沿、会话开始的同一拍）才开始计时，避免测试线程被并行用例拖慢时
            // 周期 1 在采集启动前就流逝掉一部分。
            if (!_clockStarted)
            {
                _clockStarted = true;
                _clock.Restart();
            }

            var elapsedMs = _clock.Elapsed.TotalMilliseconds;
            var cycle = elapsedMs < Cycle1DurationMs ? 1 : 2;
            var cycleElapsedMs = cycle == 1 ? elapsedMs : elapsedMs - Cycle1DurationMs;
            var distance = cycle * 1000d + cycleElapsedMs * 0.2d;

            WriteInt32(3000, cycle);
            WriteInt32(3002, _trigger);
            WriteInt32(3004, (int)Math.Round(distance));
            WriteFloat(3006, 120f);
            WriteFloat(3008, 220f);
            WriteFloat(3010, 8.5f);
            WriteFloat(3012, 1.87f);
            WriteInt32(3016, 20);
            WriteInt32(3018, 400);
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
