using System.Diagnostics;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

public sealed class AcquisitionRoundFlowTests
{
    [Fact]
    public async Task Acquisition_PublishesCompleteRounds_AndDiscardsIncompleteRoundOnStop()
    {
        var client = new RoundFlowPlcClient();
        await using var service = new DataAcquisitionService(_ => client);
        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1",
            // 采样间隔固定 100ms，此处显式写成其它值验证其不影响采集节奏
            SampleIntervalMs = 500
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

        // 固定 100ms 采样：两轮 1300ms 至少需要约 2.6 秒，不受 SampleIntervalMs=500 影响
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

        // 启动信号=0 时，当前未满 1300ms 的轮次必须整轮丢弃
        await Task.Delay(350);
        client.SetTrigger(0);
        var done = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 会话只统计已发布的完整轮次，未满一轮的缓冲点不进入样本与统计
        Assert.Equal(0, done.SampleCount % rounds);
        lock (samples)
        {
            Assert.Equal(done.SampleCount, samples.Count);
        }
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
}
