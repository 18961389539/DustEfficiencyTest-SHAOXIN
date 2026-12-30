using System.IO;
using System.Net.Sockets;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

/// <summary>
/// 采集逻辑改进项（状态机、诊断、尖峰修复、异步留痕、时间驱动模拟器、轮询重试）的确定性测试。
/// </summary>
public sealed class AcquisitionImprovementTests
{
    // ---------- 1) 会话状态机（虚拟时间，无 IO / 无真实计时器） ----------

    [Fact]
    public void StateMachine_StartIncrementStop_ProducesOrderedActionsAndCounts()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.FromHours(8)));
        var cfg = new AcquisitionSettings();
        var sm = new AcquisitionSessionStateMachine(clock, initialGeneration: 0);
        var flushCount = 0;
        // 模拟循环的 flush 回调：提交 2 个半轮网格点并登记计数（验证计数先于事件负载计算）。
        void Flush()
        {
            flushCount++;
            sm.RegisterEmittedSample(2);
        }

        var start = sm.Process(triggerValue: 1, rawCycleCount: 1, cfg, currentGeneration: 0, flushPending: Flush);
        Assert.Equal(TickTransitionKind.TriggerStart, start.Transition);
        Assert.True(start.SkipSampleThisTick);
        Assert.Collection(
            start.Actions,
            a => Assert.Equal(1, Assert.IsType<SessionStartedAction>(a).TargetCycleCount),
            a => Assert.Equal(1, Assert.IsType<CycleStartedAction>(a).CycleNumber));
        Assert.True(sm.CycleActive);
        Assert.True(sm.SessionActive);
        Assert.Equal(0, flushCount);

        sm.RegisterEmittedSample(13);
        var steady = sm.Process(1, 1, cfg, 0, Flush);
        Assert.Equal(TickTransitionKind.None, steady.Transition);
        Assert.False(steady.SkipSampleThisTick);
        Assert.Empty(steady.Actions);

        var increment = sm.Process(1, 2, cfg, 0, Flush);
        Assert.Equal(TickTransitionKind.CycleIncremented, increment.Transition);
        Assert.Equal(1, flushCount); // 周期切换前先提交旧周期半轮点
        Assert.Collection(
            increment.Actions,
            a =>
            {
                var completed = Assert.IsType<CycleCompletedAction>(a);
                Assert.Equal(1, completed.CycleNumber);
                Assert.Equal(15, completed.SamplesInCycle); // 13 + flush 登记的 2
                Assert.Equal(15, completed.TotalSampleCount);
            },
            a => Assert.Equal(2, Assert.IsType<CycleStartedAction>(a).CycleNumber));
        Assert.Equal(2, sm.CurrentCycleNumber);
        Assert.Equal(2, sm.CyclesInSession);

        sm.RegisterEmittedSample(13);
        var stop = sm.Process(0, 2, cfg, 0, Flush);
        Assert.Equal(TickTransitionKind.TriggerStop, stop.Transition);
        Assert.Equal(2, flushCount);
        Assert.Collection(
            stop.Actions,
            a => Assert.Equal(2, Assert.IsType<CycleCompletedAction>(a).CycleNumber),
            a =>
            {
                var completed = Assert.IsType<SessionCompletedAction>(a);
                Assert.Equal(30, completed.SampleCount); // 15 + 13 + flush 2
                Assert.Equal(2, completed.CompletedCycleCount);
                Assert.True(completed.TargetReached);
            });
        Assert.False(sm.CycleActive);
        Assert.False(sm.SessionActive);
    }

    [Fact]
    public void StateMachine_ZeroCycleOrRegression_ClosesSessionAndStartsNewOne()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.FromHours(8)));
        var cfg = new AcquisitionSettings();
        var sm = new AcquisitionSessionStateMachine(clock, initialGeneration: 0);
        var flushCount = 0;
        void Flush() => flushCount++;

        sm.Process(1, rawCycleCount: 5, cfg, 0, Flush);
        sm.RegisterEmittedSample(13);

        var reset = sm.Process(1, rawCycleCount: 0, cfg, 0, Flush);
        Assert.Equal(TickTransitionKind.CycleReset, reset.Transition);
        Assert.Equal(1, flushCount);
        Assert.Collection(
            reset.Actions,
            a => Assert.Equal(5, Assert.IsType<CycleCompletedAction>(a).CycleNumber),
            a => Assert.True(Assert.IsType<SessionCompletedAction>(a).TargetReached),
            a => Assert.Equal(1, Assert.IsType<SessionStartedAction>(a).TargetCycleCount),
            a => Assert.Equal(1, Assert.IsType<CycleStartedAction>(a).CycleNumber));
        Assert.Equal(1, sm.CurrentCycleNumber);
        Assert.Equal(1, sm.CyclesInSession);
        Assert.Equal(0, sm.TotalSampleCount);

        // 归零状态已锁存：后续仍读到 0 不再重复触发会话重置。
        var steadyZero = sm.Process(1, 0, cfg, 0, Flush);
        Assert.Equal(TickTransitionKind.None, steadyZero.Transition);
        Assert.Equal(1, flushCount);
    }

    [Fact]
    public void StateMachine_RetriggerWithHigherCycle_ResumesSession_AndResetGenerationStartsNewSession()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.FromHours(8)));
        var cfg = new AcquisitionSettings();
        var sm = new AcquisitionSessionStateMachine(clock, initialGeneration: 0);
        void Flush() { }

        sm.Process(1, 1, cfg, 0, Flush);
        var stop = sm.Process(0, 1, cfg, 0, Flush);
        Assert.Equal(TickTransitionKind.TriggerStop, stop.Transition);

        var resume = sm.Process(1, 2, cfg, 0, Flush);
        Assert.Equal(TickTransitionKind.TriggerStart, resume.Transition);
        Assert.IsType<SessionResumedAction>(resume.Actions[0]);
        Assert.Equal(2, sm.CyclesInSession);

        sm.Process(0, 2, cfg, 0, Flush);

        // 界面“清空视图/开始新测试”递增 generation：下一次触发必须按新会话处理（SessionStarted）。
        var restarted = sm.Process(1, 2, cfg, currentGeneration: 1, Flush);
        Assert.IsType<SessionStartedAction>(restarted.Actions[0]);
        Assert.Equal(1, sm.CyclesInSession);
    }

    [Fact]
    public void StateMachine_AbnormalShutdown_EmitsUnreachedSessionCompleted()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.FromHours(8)));
        var sm = new AcquisitionSessionStateMachine(clock, initialGeneration: 0);
        var cfg = new AcquisitionSettings();
        sm.Process(1, 3, cfg, 0, () => { });
        sm.RegisterEmittedSample(13);

        var actions = sm.BuildAbnormalShutdownActions();

        Assert.Collection(
            actions,
            a => Assert.Equal(3, Assert.IsType<CycleCompletedAction>(a).CycleNumber),
            a =>
            {
                var completed = Assert.IsType<SessionCompletedAction>(a);
                Assert.Equal(13, completed.SampleCount);
                Assert.False(completed.TargetReached);
            });
        Assert.False(sm.SessionActive);
        Assert.False(sm.CycleActive);
        Assert.Empty(sm.BuildAbnormalShutdownActions());
    }

    // ---------- 2) 孤立尖峰按索引修复/剔除 ----------

    [Fact]
    public void Spikes_InteriorSpike_IsReinterpolatedInPlace_WithoutChangingSlotCount()
    {
        var t0 = new DateTime(2026, 12, 30, 8, 0, 0);
        var distances = new[] { 0d, 50d, 320d, 150d, 200d };
        var samples = distances
            .Select((d, i) => Sample(i + 1, t0.AddMilliseconds(100 * (i + 1)), 100 * (i + 1), d))
            .ToList();

        var (result, repaired, dropped) = RoundGridBuffer.RepairOrDropIsolatedSpikes(
            samples, AcquisitionLimits.PositionSpikeThresholdMmDefault);

        Assert.Equal(1, repaired);
        Assert.Equal(0, dropped);
        Assert.Equal(5, result.Count); // 保留该格时间槽，样本数不变
        Assert.Equal(100d, result[2].Distance, 6); // (50 + 150) / 2
        Assert.Equal(samples[2].CycleElapsedMs, result[2].CycleElapsedMs);
        Assert.Equal(320d, samples[2].Distance, 6); // 原列表不被修改
    }

    [Fact]
    public void Spikes_LeadingSpike_IsDropped_AndThresholdIsConfigurable()
    {
        var t0 = new DateTime(2026, 12, 30, 8, 0, 0);
        var distances = new[] { 591.2, 2.4, 48.1, 98.3, 148.1 };
        var samples = distances
            .Select((d, i) => Sample(i + 1, t0.AddMilliseconds(100 * (i + 1)), 100 * (i + 1), d))
            .ToList();

        var (result, repaired, dropped) = RoundGridBuffer.RepairOrDropIsolatedSpikes(
            samples, AcquisitionLimits.PositionSpikeThresholdMmDefault);
        Assert.Equal(0, repaired);
        Assert.Equal(1, dropped);
        Assert.Equal(4, result.Count);
        Assert.Equal(2.4, result[0].Distance, 3);

        // 阈值放宽到 700 mm 后同样的数据不再判为尖峰（阈值可配置）。
        var (keptAll, repairedWide, droppedWide) = RoundGridBuffer.RepairOrDropIsolatedSpikes(samples, 700d);
        Assert.Equal(0, repairedWide);
        Assert.Equal(0, droppedWide);
        Assert.Equal(5, keptAll.Count);
    }

    [Fact]
    public void ValidateSettings_RejectsInvalidSpikeThreshold()
    {
        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { PositionSpikeThresholdMm = 5d }));
        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { PositionSpikeThresholdMm = double.NaN }));
        DataAcquisitionService.ValidateSettings(new AcquisitionSettings { PositionSpikeThresholdMm = 185d });
    }

    // ---------- 3) 诊断统计 ----------

    [Fact]
    public void Diagnostics_Snapshot_ComputesPercentilesAndCounters()
    {
        var diagnostics = new AcquisitionDiagnostics();
        for (var i = 1; i <= 100; i++)
        {
            diagnostics.RecordPoll(durationMs: i, intervalSincePreviousPollMs: i > 1 ? 20d : 0d, late: i > 20);
        }

        diagnostics.RecordRetry();
        diagnostics.RecordRetry();
        diagnostics.RecordPollFailure();
        diagnostics.RecordDecodeError();
        diagnostics.RecordReconnect();
        diagnostics.RecordRoundDropped();
        diagnostics.RecordSpikesRepaired(3);
        diagnostics.RecordSpikesDropped(1);

        var snapshot = diagnostics.Snapshot();
        Assert.Equal(100, snapshot.PollCount);
        Assert.Equal(80, snapshot.LatePollCount);
        Assert.Equal(2, snapshot.PollRetryCount);
        Assert.Equal(1, snapshot.PollFailureCount);
        Assert.Equal(1, snapshot.DecodeErrorCount);
        Assert.Equal(1, snapshot.ReconnectCount);
        Assert.Equal(1, snapshot.RoundsDropped);
        Assert.Equal(3, snapshot.SpikesRepaired);
        Assert.Equal(1, snapshot.SpikesDropped);
        Assert.Equal(50d, snapshot.PollDurationP50Ms, 3);
        Assert.Equal(95d, snapshot.PollDurationP95Ms, 3);
        Assert.Equal(100d, snapshot.PollDurationMaxMs, 3);
        Assert.Contains("轮询 100 次", snapshot.ToShortText());

        diagnostics.Reset();
        Assert.Equal(0, diagnostics.Snapshot().PollCount);
    }

    // ---------- 4) 原始留痕异步批量落盘 ----------

    [Fact]
    public void RawSampleTraceRecorder_QueuesWithoutBlocking_AndFlushesAllOnStop()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dust-raw-trace-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var recorder = new RawSampleTraceRecorder();
            var path = recorder.Start("异步留痕会话", tempDir);
            var t0 = new DateTime(2026, 12, 30, 8, 0, 0);
            const int count = 1500;
            for (var i = 0; i < count; i++)
            {
                recorder.Append(Sample(i + 1, t0.AddMilliseconds(20 * i), 20 * i, i * 0.5));
            }

            recorder.Append(Sample(count + 1, t0.AddSeconds(60), 60000, 1d)); // 会话停止前入队
            recorder.Stop();

            Assert.Equal(0, recorder.DroppedSampleCount);
            Assert.Equal(0, recorder.WriteFailureCount);
            Assert.Equal(count + 1, recorder.WrittenSampleCount);

            var lines = File.ReadAllLines(path);
            Assert.Equal(count + 2, lines.Length); // 表头 + 所有样本
            Assert.Contains("CycleNumber", lines[0]);
            Assert.Contains("749.50", lines[^2]); // 第 1500 条：distance = 1499 * 0.5
            Assert.Null(recorder.CurrentFilePath);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // ---------- 5) 模拟器按时间推进（虚拟时间） ----------

    [Fact]
    public async Task Simulator_AdvancesByTimeNotReadCount_AndAutoSweepCompletesWithVirtualClock()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.FromHours(8)));
        var sim = new SimulatedPlcClient(clock);
        var settings = new AcquisitionSettings { PositionDecimalPlaces = 0 };
        sim.UpdateSettings(settings);
        await sim.ConnectAsync("127.0.0.1", 502);

        // 同一时刻连续读两次：距离不因读取次数增加而前进（旧实现每读一次 +20mm）。
        var first = await ReadSnapshotAsync(sim, settings);
        var second = await ReadSnapshotAsync(sim, settings);
        Assert.Equal(20, first.Distance);
        Assert.Equal(20, second.Distance);

        // 时间前进 100 ms：步数 = floor(100 / 20) + 1 = 6 → 120 mm。
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var after100ms = await ReadSnapshotAsync(sim, settings);
        Assert.Equal(120, after100ms.Distance);

        // 自动仿真：3 个周期各约 470 ms（第 24 步超过 460 mm 即切换），虚拟时间瞬间推进。
        sim.StartAutoSweep(totalCycles: 3);
        var cycle1 = await ReadSnapshotAsync(sim, settings);
        Assert.Equal(1, cycle1.RawCycleCount);
        Assert.Equal(1, cycle1.Trigger);

        clock.Advance(TimeSpan.FromMilliseconds(470));
        var cycle2 = await ReadSnapshotAsync(sim, settings);
        Assert.Equal(2, cycle2.RawCycleCount);
        Assert.Equal(1, cycle2.Trigger);
        Assert.Equal(0, cycle2.Distance);

        clock.Advance(TimeSpan.FromMilliseconds(470));
        var cycle3 = await ReadSnapshotAsync(sim, settings);
        Assert.Equal(3, cycle3.RawCycleCount);
        Assert.Equal(1, cycle3.Trigger);

        clock.Advance(TimeSpan.FromMilliseconds(470));
        var finished = await ReadSnapshotAsync(sim, settings);
        Assert.Equal(3, finished.RawCycleCount);
        Assert.Equal(0, finished.Trigger); // 到达目标周期数后自动拉低触发
    }

    // ---------- 6) 采集服务：瞬时失败拍内重试 / 连续失败升级 / 秤值随样本携带 ----------

    [Fact]
    public async Task Acquisition_TransientReadFailure_IsRetriedWithinTick_AndDoesNotAbortSession()
    {
        var client = new FlakySignalPlcClient();
        await using var service = new DataAcquisitionService(_ => client);
        var samples = new List<MeasurementSample>();
        var errors = new List<string>();
        service.SampleReceived += (_, sample) =>
        {
            lock (samples)
            {
                samples.Add(sample);
            }
        };
        service.ErrorOccurred += (_, message) =>
        {
            lock (errors)
            {
                errors.Add(message);
            }
        };
        service.ScaleWeightProvider = () => 7.5f;

        await service.ConnectAsync(new AcquisitionSettings { IpAddress = "127.0.0.1" });
        service.StartMonitoring();
        await WaitUntilAsync(() => { lock (samples) { return samples.Count >= 2; } }, TimeSpan.FromSeconds(10));

        await WaitUntilAsync(
            () => { lock (samples) { return samples.Count >= DataAcquisitionService.SamplesPerRound + 2; } },
            TimeSpan.FromSeconds(10));

        // 注入一次瞬时 IOException：同一拍内重试成功，采集不中断、不进入 Error。
        client.FailNextReadCount = 1;
        await WaitUntilAsync(() => service.Diagnostics.Snapshot().PollRetryCount >= 1, TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => service.Diagnostics.Snapshot().PollCount >= 3, TimeSpan.FromSeconds(5));

        Assert.Equal(AcquisitionState.Acquiring, service.State);
        Assert.Empty(errors);

        // 秤值由采集服务在 20 ms 原始点采样时刻携带，网格样本插值后仍保持一致。
        lock (samples)
        {
            Assert.Contains(samples, s => Math.Abs(s.ScaleWeight - 7.5f) < 0.01f);
        }

        // 连续 3 拍失败 → 升级为 Error 并触发 ErrorOccurred；异常收尾仍会提交已到达网格点并完成会话。
        var completed = new TaskCompletionSource<AcquisitionSessionCompletedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SessionCompleted += (_, e) => completed.TrySetResult(e);
        client.FailAllReads = true;

        var done = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(done.TargetReached);
        lock (samples)
        {
            Assert.Equal(done.SampleCount, samples.Count);
        }

        Assert.Equal(AcquisitionState.Error, service.State);
        await WaitUntilAsync(
            () => { lock (errors) { return errors.Count > 0; } },
            TimeSpan.FromSeconds(5));
    }

    private static MeasurementSample Sample(long index, DateTime timestamp, double elapsedMs, double distance) =>
        new(
            index,
            timestamp,
            elapsedMs,
            TriggerValue: 1,
            Distance: distance,
            Pressure: 120f,
            Voltage: 220f,
            Current: 8f,
            Power: 1.87f,
            CycleNumber: 1,
            CycleElapsedMs: elapsedMs,
            ScaleWeight: 0f,
            StartPosition: 20,
            EndPosition: 440,
            ForceDirection: ForceDirection.Push);

    private static async Task<(int RawCycleCount, int Trigger, int Distance)> ReadSnapshotAsync(
        SimulatedPlcClient sim,
        AcquisitionSettings settings)
    {
        var regs = await sim.ReadHoldingRegistersAsync(settings.SlaveId, 3000, 100);
        var cycle = (int)RegisterValueDecoder.DecodeAsDouble(regs.AsSpan(0, 2), settings.CycleCountDataType, settings.ByteOrder);
        var trigger = (int)RegisterValueDecoder.DecodeAsDouble(regs.AsSpan(2, 2), settings.TriggerDataType, settings.ByteOrder);
        var distance = (int)RegisterValueDecoder.DecodeAsDouble(regs.AsSpan(4, 2), settings.DistanceDataType, settings.ByteOrder);
        return (cycle, trigger, distance);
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

    /// <summary>可手动推进的虚拟时间基准（模拟器与状态机测试用）。</summary>
    private sealed class FixedTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _now.UtcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    /// <summary>
    /// 恒定输出 触发=1 / 周期=1 / 距离=100 的测试 PLC；可注入单次瞬时 IOException 或持续 IO 失败，
    /// 用于验证拍内重试与连续失败升级逻辑。
    /// </summary>
    private sealed class FlakySignalPlcClient : IPlcClient
    {
        public bool IsConnected { get; private set; }
        public int FailNextReadCount { get; set; }
        public bool FailAllReads { get; set; }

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
            if (FailAllReads)
            {
                throw new IOException("模拟持续链路失败");
            }

            if (FailNextReadCount > 0)
            {
                FailNextReadCount--;
                throw new IOException("模拟瞬时链路失败");
            }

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

            WriteInt32(3000, 1);
            WriteInt32(3002, 1);
            WriteInt32(3004, 100);
            WriteFloat(3006, 120f);
            WriteFloat(3008, 220f);
            WriteFloat(3010, 8.5f);
            WriteFloat(3012, 1.87f);
            WriteInt32(3016, 20);
            WriteInt32(3018, 440);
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
