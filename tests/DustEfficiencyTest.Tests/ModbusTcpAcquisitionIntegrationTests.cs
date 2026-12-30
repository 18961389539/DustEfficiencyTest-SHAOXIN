using System.Net;
using System.Net.Sockets;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using NModbus;
using NModbus.Data;

namespace DustEfficiencyTest.Tests;

public sealed class ModbusTcpAcquisitionIntegrationTests
{
    [Fact]
    public async Task Acquisition_PositionDecimalPlaces_ScalesRawRegistersAndSamples()
    {
        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1",
            UseSimulator = true,
            PositionDecimalPlaces = 2,
            AshSpreadDecimalPlaces = 1,
            AshPressDecimalPlaces = 3
        };

        await using var service = new DataAcquisitionService(useSim =>
            useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        await service.ConnectAsync(settings);

        var readback = await service.TestReadOnceAsync(settings);
        Assert.Equal(20d, readback.Distance);
        Assert.Equal(20d, readback.StartPosition);
        Assert.Equal(440d, readback.EndPosition);
        Assert.Equal(2000d, readback.ChannelReadbacks[PlcReadbackChannelKeys.Distance].Value);
        Assert.Equal(2000d, readback.ChannelReadbacks[PlcReadbackChannelKeys.StartPosition].Value);
        Assert.Equal(44000d, readback.ChannelReadbacks[PlcReadbackChannelKeys.EndPosition].Value);
        Assert.Equal(1000d, readback.ChannelReadbacks[PlcReadbackChannelKeys.AshSpreadStart].Value);
        Assert.Equal(2000d, readback.ChannelReadbacks[PlcReadbackChannelKeys.AshSpreadEnd].Value);
        Assert.Equal(400000d, readback.ChannelReadbacks[PlcReadbackChannelKeys.AshPressStart].Value);
        Assert.Equal(450000d, readback.ChannelReadbacks[PlcReadbackChannelKeys.AshPressEnd].Value);
        Assert.Equal(1d, readback.ChannelReadbacks[PlcReadbackChannelKeys.ForceDirection].Value);
        Assert.Equal(ForceDirection.Push, readback.ForceDirection);

        var programInfo = await service.ReadProgramPositionsAsync(settings);
        Assert.Equal(100d, programInfo.AshSpreadStart);
        Assert.Equal(200d, programInfo.AshSpreadEnd);
        Assert.Equal(100d, programInfo.AshSpreadLength);
        Assert.Equal(400d, programInfo.AshPressStart);
        Assert.Equal(450d, programInfo.AshPressEnd);
        Assert.Equal(50d, programInfo.AshPressLength);
        Assert.Equal(2, programInfo.AshSpreadCount);
        Assert.Equal(3, programInfo.AshPressCount);

        await service.ConnectAsync(settings);

        var samples = new List<MeasurementSample>();
        var liveReadings = new List<LiveReadingsEventArgs>();
        service.LiveReadingsReceived += (_, e) => liveReadings.Add(e);
        service.SampleReceived += (_, sample) =>
        {
            lock (samples)
            {
                samples.Add(sample);
            }
        };

        service.SetSimulatorTrigger(1);
        service.StartMonitoring();

        await WaitUntilAsync(
            () =>
            {
                lock (samples)
                {
                    return samples.Any(s => s.ForceDirection == ForceDirection.Push)
                        && samples.Any(s => s.ForceDirection == ForceDirection.Pull);
                }
            },
            TimeSpan.FromSeconds(10));

        lock (samples)
        {
            Assert.All(samples, s =>
            {
                Assert.Equal(20d, s.StartPosition);
                Assert.Equal(440d, s.EndPosition);
                // 表格样本由 20 ms 原始流插值到 100 ms 网格，数值落在相邻两个仿真步长之间且非负
                Assert.True(s.Distance >= 0d);
                if (s.ForceDirection == ForceDirection.Push)
                {
                    Assert.True(s.Distance <= 230d);
                    Assert.Equal("推力", s.ForceDirectionText);
                }
                else
                {
                    Assert.Equal(ForceDirection.Pull, s.ForceDirection);
                    Assert.True(s.Distance > 230d);
                    Assert.Equal("拉力", s.ForceDirectionText);
                }
            });
        }

        Assert.NotEmpty(liveReadings);
        Assert.All(liveReadings, e =>
        {
            Assert.Equal(20d, e.StartPosition);
            Assert.Equal(440d, e.EndPosition);
        });

        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { PositionDecimalPlaces = 5 }));
        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { AshSpreadDecimalPlaces = 5 }));
        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { AshPressDecimalPlaces = 5 }));
    }

    [Fact]
    public async Task Acquisition_ProgramInfoAddresses_AreConfigurableAndScaledIndependently()
    {
        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1",
            UseSimulator = true,
            PositionDecimalPlaces = 0,
            AshSpreadDecimalPlaces = 2,
            AshPressDecimalPlaces = 1,
            AshSpreadStartAddress = "D110",
            AshSpreadEndAddress = "D210",
            AshPressStartAddress = "D410",
            AshPressEndAddress = "D460",
            AshSpreadCountAddress = "D260",
            AshPressCountAddress = "D510"
        };

        await using var service = new DataAcquisitionService(useSim =>
            useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        await service.ConnectAsync(settings);

        var programInfo = await service.ReadProgramPositionsAsync(settings);
        Assert.Equal(100d, programInfo.AshSpreadStart);
        Assert.Equal(200d, programInfo.AshSpreadEnd);
        Assert.Equal(400d, programInfo.AshPressStart);
        Assert.Equal(450d, programInfo.AshPressEnd);
        Assert.Equal(2, programInfo.AshSpreadCount);
        Assert.Equal(3, programInfo.AshPressCount);

        var single = await service.TestReadChannelAsync(settings, PlcReadbackChannelKeys.AshSpreadEnd);
        Assert.Equal(20000d, single.Value);

        var spreadCount = await service.TestReadChannelAsync(settings, PlcReadbackChannelKeys.AshSpreadCount);
        Assert.Equal(2d, spreadCount.Value);
        var pressCount = await service.TestReadChannelAsync(settings, PlcReadbackChannelKeys.AshPressCount);
        Assert.Equal(3d, pressCount.Value);
        var forceDirection = await service.TestReadChannelAsync(settings, PlcReadbackChannelKeys.ForceDirection);
        Assert.Equal(1d, forceDirection.Value);

        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { AshSpreadCountAddress = "M10" }));
        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { AshPressCountDataType = PlcDataType.Float32 }));
        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { ForceDirectionAddress = "M10" }));
        Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(
            new AcquisitionSettings { ForceDirectionDataType = PlcDataType.Float32 }));
    }

    [Fact]
    public async Task Acquisition_TreatsZeroD312AsCycle1AndRejectsNegativeCount()
    {
        var client = new ZeroCycleCountPlcClient();
        await using var service = new DataAcquisitionService(_ => client);
        var samples = new List<MeasurementSample>();
        service.SampleReceived += (_, sample) =>
        {
            lock (samples)
            {
                samples.Add(sample);
            }
        };

        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1",
        };

        await service.ConnectAsync(settings);
        service.StartMonitoring();

        await WaitUntilAsync(
            () =>
            {
                lock (samples)
                {
                    return samples.Count >= 2;
                }
            },
            TimeSpan.FromSeconds(10));

        lock (samples)
        {
            Assert.All(samples, s => Assert.Equal(1, s.CycleNumber));
        }

        // 周期号寄存器读到非法值（-1 按 UInt32 解码为 4294967295）：只跳过该拍并计入解码错误，
        // 不视为断线、不终止整轮采集（瞬时寄存器异常不应把整个会话打成 Error）。
        var countBeforeInvalid = samples.Count;
        client.SetRawCycleWord(0xFFFF);
        await WaitUntilAsync(
            () => service.Diagnostics.Snapshot().DecodeErrorCount >= 1,
            TimeSpan.FromSeconds(5));
        Assert.Equal(AcquisitionState.Acquiring, service.State);

        // 恢复合法周期号后采集自动继续，且仍归属周期 1，没有产生非法周期号的样本。
        client.SetCycleCount(1);
        await WaitUntilAsync(
            () =>
            {
                lock (samples)
                {
                    return samples.Count >= countBeforeInvalid + 2;
                }
            },
            TimeSpan.FromSeconds(10));
        lock (samples)
        {
            Assert.All(samples, s => Assert.Equal(1, s.CycleNumber));
        }
    }

    [Fact]
    public async Task RealModbusTcp_SingleTriggerWithChangingD312_Collects1To10Curves()
    {
        var port = GetAvailableTcpPort();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();

        var factory = new ModbusFactory();
        var network = factory.CreateSlaveNetwork(listener);
        var dataStore = new DefaultSlaveDataStore();
        var slave = factory.CreateSlave(1, dataStore);
        network.AddSlave(slave);

        using var slaveCts = new CancellationTokenSource();
        var listenTask = network.ListenAsync(slaveCts.Token);

        try
        {
            var settings = new AcquisitionSettings
            {
                IpAddress = "127.0.0.1",
                Port = port,
                SlaveId = 1,
                ByteOrder = ByteOrder32.CDAB
            };

            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            WriteUInt32(dataStore, 3000, 1, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3004, 350, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3006, 145.6f, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3008, 221.5f, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3010, 10.25f, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3012, 2.27f, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3014, 18.45f, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3016, 20, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3018, 500, ByteOrder32.CDAB);

            await using var service = new DataAcquisitionService(_ => new NModbusTcpClient());
            var startedTcs = new TaskCompletionSource<AcquisitionSessionStartedEventArgs>();
            var completedTcs = new TaskCompletionSource<AcquisitionSessionCompletedEventArgs>();
            var samples = new List<MeasurementSample>();
            var sessionStartCount = 0;

            service.SessionStarted += (_, args) =>
            {
                Interlocked.Increment(ref sessionStartCount);
                startedTcs.TrySetResult(args);
            };
            service.SessionCompleted += (_, args) => completedTcs.TrySetResult(args);
            service.SampleReceived += (_, sample) =>
            {
                lock (samples)
                {
                    samples.Add(sample);
                }
            };

            await service.ConnectAsync(settings);
            service.StartMonitoring();

            await Task.Delay(100);
            Assert.Empty(samples);

            // Start D3002 = 1 and step D3000 from 1 to 10 during acquisition
            WriteInt32(dataStore, 3002, 1, ByteOrder32.CDAB);
            await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

            for (uint cycle = 1; cycle <= 10; cycle++)
            {
                WriteUInt32(dataStore, 3000, cycle, ByteOrder32.CDAB);
                WriteInt32(dataStore, 3004, (int)(cycle * 30), ByteOrder32.CDAB);
                await WaitUntilAsync(
                    () =>
                    {
                        lock (samples)
                        {
                            return samples.Any(s => s.CycleNumber == cycle);
                        }
                    },
                    // 固定 100ms 采样，每轮 13 点（约 1.3s）才会发布；并行测试下留足余量
                    TimeSpan.FromSeconds(10));
            }

            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            var completed = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, sessionStartCount);
            Assert.Equal(10, completed.CompletedCycleCount);
            Assert.Equal(10, completed.TargetCycleCount);
            Assert.Equal(AcquisitionState.MonitoringTrigger, service.State);

            MeasurementSample first;
            lock (samples)
            {
                Assert.Equal(Enumerable.Range(1, 10).ToArray(), samples.Select(s => s.CycleNumber).Distinct().Order().ToArray());
                first = samples[0];
            }
            Assert.Equal(0f, first.ScaleWeight, precision: 2);
            Assert.Equal(20, first.StartPosition);
            Assert.Equal(500, first.EndPosition);
        }
        finally
        {
            await slaveCts.CancelAsync();
            listener.Stop();
            try
            {
                await listenTask;
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task RealModbusTcp_MultipleD4Pulses_AccumulatesWhenD312IncreasesAndResetsWhenD312Is1()
    {
        var port = GetAvailableTcpPort();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();

        var factory = new ModbusFactory();
        var network = factory.CreateSlaveNetwork(listener);
        var dataStore = new DefaultSlaveDataStore();
        var slave = factory.CreateSlave(1, dataStore);
        network.AddSlave(slave);

        using var slaveCts = new CancellationTokenSource();
        var listenTask = network.ListenAsync(slaveCts.Token);

        try
        {
            var settings = new AcquisitionSettings
            {
                IpAddress = "127.0.0.1",
                Port = port,
                SlaveId = 1,
                ByteOrder = ByteOrder32.CDAB
            };

            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            WriteUInt32(dataStore, 3000, 1, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3004, 350, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3006, 145.6f, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3008, 221.5f, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3010, 10.25f, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3012, 2.27f, ByteOrder32.CDAB);
            WriteFloat32(dataStore, 3014, 15.0f, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3016, 10, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3018, 500, ByteOrder32.CDAB);

            await using var service = new DataAcquisitionService(_ => new NModbusTcpClient());
            var sessionStartCount = 0;
            var sessionResumeCount = 0;
            var sessionCompleteCount = 0;
            var samples = new List<MeasurementSample>();

            service.SessionStarted += (_, _) => Interlocked.Increment(ref sessionStartCount);
            service.SessionResumed += (_, _) => Interlocked.Increment(ref sessionResumeCount);
            service.SessionCompleted += (_, _) => Interlocked.Increment(ref sessionCompleteCount);
            service.SampleReceived += (_, sample) =>
            {
                lock (samples)
                {
                    samples.Add(sample);
                }
            };

            await service.ConnectAsync(settings);
            service.StartMonitoring();

            // Pulse 1: D3000 = 1
            WriteInt32(dataStore, 3002, 1, ByteOrder32.CDAB);
            await WaitUntilAsync(() => { lock (samples) { return samples.Any(s => s.CycleNumber == 1); } }, TimeSpan.FromSeconds(10));
            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            await WaitUntilAsync(() => Volatile.Read(ref sessionCompleteCount) == 1, TimeSpan.FromSeconds(10));

            // Pulse 2: D3000 = 2 -> resumes same session!
            WriteUInt32(dataStore, 3000, 2, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3002, 1, ByteOrder32.CDAB);
            await WaitUntilAsync(() => { lock (samples) { return samples.Any(s => s.CycleNumber == 2); } }, TimeSpan.FromSeconds(10));
            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            await WaitUntilAsync(() => Volatile.Read(ref sessionCompleteCount) == 2, TimeSpan.FromSeconds(10));

            Assert.Equal(1, sessionStartCount);
            Assert.Equal(1, sessionResumeCount);

            // Pulse 3: D3000 resets to 1 -> starts a brand new session!
            WriteUInt32(dataStore, 3000, 1, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3002, 1, ByteOrder32.CDAB);
            await WaitUntilAsync(() => Volatile.Read(ref sessionStartCount) == 2, TimeSpan.FromSeconds(10));
            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            await WaitUntilAsync(() => Volatile.Read(ref sessionCompleteCount) == 3, TimeSpan.FromSeconds(10));
        }
        finally
        {
            await slaveCts.CancelAsync();
            listener.Stop();
            try
            {
                await listenTask;
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task Acquisition_CycleCountResetWhileIdle_WaitsForNextTriggerToStartFreshSession()
    {
        var client = new MutablePlcClient { Trigger = 1, CycleCount = 1 };
        await using var service = new DataAcquisitionService(_ => client);
        var sessionStarts = 0;
        var sessionCompleted = 0;
        var samples = new List<MeasurementSample>();

        service.SessionStarted += (_, _) => Interlocked.Increment(ref sessionStarts);
        service.SessionCompleted += (_, _) => Interlocked.Increment(ref sessionCompleted);
        service.SampleReceived += (_, sample) =>
        {
            lock (samples)
            {
                samples.Add(sample);
            }
        };

        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1",
        };

        await service.ConnectAsync(settings);
        service.StartMonitoring();

        await WaitUntilAsync(
            () =>
            {
                lock (samples)
                {
                    return samples.Count >= 2;
                }
            },
            TimeSpan.FromSeconds(10));
        Assert.Equal(1, sessionStarts);

        // 方向寄存器为 2 时采样点标记为拉力
        lock (samples)
        {
            Assert.NotEmpty(samples);
            Assert.All(samples, s => Assert.Equal(ForceDirection.Pull, s.ForceDirection));
        }

        // 采集中次数归零：结束旧周期并开启新会话（由界面清空旧曲线）。
        client.CycleCount = 0;
        await WaitUntilAsync(() => Volatile.Read(ref sessionStarts) == 2, TimeSpan.FromSeconds(8));
        Assert.Equal(1, Volatile.Read(ref sessionCompleted));

        // 持续为 0 不重复触发新会话。
        await Task.Delay(250);
        Assert.Equal(2, Volatile.Read(ref sessionStarts));

        // 触发停止后，空闲时次数归零不应立即清空/开启新会话，等待下一次触发再开始新测试。
        client.Trigger = 0;
        await WaitUntilAsync(() => service.State == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(8));
        var completedAfterStop = Volatile.Read(ref sessionCompleted);

        client.CycleCount = 1;
        // 固定 100ms 轮询：至少留出一个轮询周期让空闲态读到 CycleCount=1 并解除 zeroCycleLatched。
        await Task.Delay(300);
        client.CycleCount = 0;
        await Task.Delay(350);
        Assert.Equal(2, Volatile.Read(ref sessionStarts));
        Assert.Equal(completedAfterStop, Volatile.Read(ref sessionCompleted));

        // 下一次读取到触发（新测试）时才开启新会话，由界面清空旧曲线。
        client.Trigger = 1;
        await WaitUntilAsync(() => Volatile.Read(ref sessionStarts) == 3, TimeSpan.FromSeconds(8));
        client.Trigger = 0;
        await WaitUntilAsync(
            () => service.State == AcquisitionState.MonitoringTrigger
                  && Volatile.Read(ref sessionCompleted) == completedAfterStop + 1,
            TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task Acquisition_ReadsAllChannelsInSingleBatchEveryPoll()
    {
        var client = new RecordingPlcClient { Trigger = 0, CycleCount = 1 };
        await using var service = new DataAcquisitionService(_ => client);
        var samples = new List<MeasurementSample>();
        service.SampleReceived += (_, sample) =>
        {
            lock (samples)
            {
                samples.Add(sample);
            }
        };

        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1",
        };

        await service.ConnectAsync(settings);
        service.StartMonitoring();

        // 空闲等待阶段也应每轮读取全部通道
        await WaitUntilAsync(() => client.ReadCount >= 2, TimeSpan.FromSeconds(2));

        client.Trigger = 1;
        await WaitUntilAsync(
            () =>
            {
                lock (samples)
                {
                    return samples.Count >= 2;
                }
            },
            TimeSpan.FromSeconds(10));
        client.Trigger = 0;
        await WaitUntilAsync(() => service.State == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(2));

        List<(ushort Start, ushort Count)> reads;
        lock (client.Reads)
        {
            reads = client.Reads.ToList();
        }

        Assert.NotEmpty(reads);
        // 默认地址 D3000~D3019 与施力方向 D3034~D3035 连续合并，触发值 D3002 也并入同一批，每轮仅 1 条 FC03 请求
        Assert.All(reads, r =>
        {
            Assert.Equal((ushort)3000, r.Start);
            Assert.Equal((ushort)36, r.Count);
        });
        Assert.Equal(0, client.CoilReadCount);

        lock (samples)
        {
            var sample = samples[0];
            Assert.Equal(1, sample.CycleNumber);
            Assert.Equal(1, sample.TriggerValue);
            Assert.Equal(100, sample.Distance);
            Assert.Equal(120f, sample.Pressure, 2);
            Assert.Equal(220f, sample.Voltage, 2);
            Assert.Equal(8f, sample.Current, 2);
            Assert.Equal(1800f, sample.Power, 2);
            Assert.Equal(20, sample.StartPosition);
            Assert.Equal(500, sample.EndPosition);
            Assert.Equal(ForceDirection.Push, sample.ForceDirection);
        }
    }

    private sealed class RecordingPlcClient : IPlcClient
    {
        private int _trigger;
        private int _cycleCount = 1;
        private int _forceDirection = ForceDirectionExtensions.PushPlcValue;

        public int ForceDirection
        {
            get => Volatile.Read(ref _forceDirection);
            set => Volatile.Write(ref _forceDirection, value);
        }

        public List<(ushort Start, ushort Count)> Reads { get; } = new();
        public int CoilReadCount { get; private set; }

        public int ReadCount
        {
            get
            {
                lock (Reads)
                {
                    return Reads.Count;
                }
            }
        }

        public int Trigger
        {
            get => Volatile.Read(ref _trigger);
            set => Volatile.Write(ref _trigger, value);
        }

        public int CycleCount
        {
            get => Volatile.Read(ref _cycleCount);
            set => Volatile.Write(ref _cycleCount, value);
        }

        public bool IsConnected { get; private set; }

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
            lock (Reads)
            {
                Reads.Add((startAddress, numberOfPoints));
            }

            var result = new ushort[numberOfPoints];

            void Set(ushort addr, ushort value)
            {
                var offset = addr - startAddress;
                if (offset >= 0 && offset < numberOfPoints)
                {
                    result[offset] = value;
                }
            }

            void SetInt32(ushort addr, int value)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeInt32(value, ByteOrder32.CDAB);
                Set(addr, r0);
                Set((ushort)(addr + 1), r1);
            }

            void SetFloat32(ushort addr, float value)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeFloat32(value, ByteOrder32.CDAB);
                Set(addr, r0);
                Set((ushort)(addr + 1), r1);
            }

            SetInt32(3000, CycleCount);
            SetInt32(3002, Trigger);
            SetInt32(3004, 100);
            SetFloat32(3006, 120f);
            SetFloat32(3008, 220f);
            SetFloat32(3010, 8f);
            SetFloat32(3012, 1800f);
            SetInt32(3016, 20);
            SetInt32(3018, 500);
            SetInt32(3034, ForceDirection);
            return Task.FromResult(result);
        }

        public Task<bool[]> ReadCoilsAsync(
            byte slaveId,
            ushort startAddress,
            ushort numberOfPoints,
            CancellationToken cancellationToken = default)
        {
            CoilReadCount++;
            return Task.FromResult(new bool[numberOfPoints]);
        }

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

    private sealed class MutablePlcClient : IPlcClient
    {
        private int _trigger;
        private int _cycleCount = 1;

        public int Trigger
        {
            get => Volatile.Read(ref _trigger);
            set => Volatile.Write(ref _trigger, value);
        }

        public int CycleCount
        {
            get => Volatile.Read(ref _cycleCount);
            set => Volatile.Write(ref _cycleCount, value);
        }

        public bool IsConnected { get; private set; }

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

            void Set(ushort addr, ushort value)
            {
                var offset = addr - startAddress;
                if (offset >= 0 && offset < numberOfPoints)
                {
                    result[offset] = value;
                }
            }

            void SetInt32(ushort addr, int value)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeInt32(value, ByteOrder32.CDAB);
                Set(addr, r0);
                Set((ushort)(addr + 1), r1);
            }

            void SetFloat32(ushort addr, float value)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeFloat32(value, ByteOrder32.CDAB);
                Set(addr, r0);
                Set((ushort)(addr + 1), r1);
            }

            SetInt32(3000, CycleCount);
            SetInt32(3002, Trigger);
            SetInt32(3004, 100);
            SetFloat32(3006, 120f);
            SetFloat32(3008, 220f);
            SetFloat32(3010, 8f);
            SetFloat32(3012, 1800f);
            SetInt32(3016, 20);
            SetInt32(3018, 500);
            SetInt32(3034, ForceDirectionExtensions.PullPlcValue);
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

    private static void WriteInt32(DefaultSlaveDataStore store, ushort address, int value, ByteOrder32 order)
    {
        var (r0, r1) = RegisterValueDecoder.EncodeInt32(value, order);
        store.HoldingRegisters.WritePoints(address, new[] { r0, r1 });
    }

    private static void WriteUInt32(DefaultSlaveDataStore store, ushort address, uint value, ByteOrder32 order)
    {
        var (r0, r1) = RegisterValueDecoder.EncodeInt32(unchecked((int)value), order);
        store.HoldingRegisters.WritePoints(address, new[] { r0, r1 });
    }

    private static void WriteFloat32(DefaultSlaveDataStore store, ushort address, float value, ByteOrder32 order)
    {
        var (r0, r1) = RegisterValueDecoder.EncodeFloat32(value, order);
        store.HoldingRegisters.WritePoints(address, new[] { r0, r1 });
    }

    private static int GetAvailableTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        if (!condition())
        {
            throw new TimeoutException("等待测试条件超时。");
        }
    }

    private sealed class ZeroCycleCountPlcClient : IPlcClient
    {
        private ushort _cycleWord0;
        private ushort _cycleWord1;
        public bool IsConnected { get; private set; }

        /// <summary>把周期号寄存器 3000/3001 都写成指定原始字（用于构造非法/负值）。</summary>
        public void SetRawCycleWord(ushort word)
        {
            _cycleWord0 = word;
            _cycleWord1 = word;
        }

        public void SetCycleCount(uint count)
        {
            var (r0, r1) = RegisterValueDecoder.EncodeInt32((int)count, ByteOrder32.CDAB);
            _cycleWord0 = r0;
            _cycleWord1 = r1;
        }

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
            var values = new ushort[numberOfPoints];
            for (var i = 0; i < numberOfPoints; i++)
            {
                var addr = startAddress + i;
                if (addr == 3002)
                {
                    values[i] = 1;
                }
                else if (addr == 3000)
                {
                    values[i] = _cycleWord0;
                }
                else if (addr == 3001)
                {
                    values[i] = _cycleWord1;
                }
            }

            return Task.FromResult(values);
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
