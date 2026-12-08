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
            SampleIntervalMs = 25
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
            TimeSpan.FromSeconds(2));

        lock (samples)
        {
            Assert.All(samples, s => Assert.Equal(1, s.CycleNumber));
        }

        // Now set D312 to negative (-1 as Int16 0xFFFF): should report error cleanly
        var errorTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ErrorOccurred += (_, msg) => errorTcs.TrySetResult(msg);
        client.SetRawCycleWord(0xFFFF);

        var error = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("D3000", error);
        Assert.Equal(AcquisitionState.Error, service.State);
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
                SampleIntervalMs = 30,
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
            await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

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
                    TimeSpan.FromSeconds(3));
            }

            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            var completed = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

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
            Assert.Equal(18.45f, first.ScaleWeight, precision: 2);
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
                SampleIntervalMs = 35,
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
            await WaitUntilAsync(() => { lock (samples) { return samples.Any(s => s.CycleNumber == 1); } }, TimeSpan.FromSeconds(2));
            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            await WaitUntilAsync(() => Volatile.Read(ref sessionCompleteCount) == 1, TimeSpan.FromSeconds(2));

            // Pulse 2: D3000 = 2 -> resumes same session!
            WriteUInt32(dataStore, 3000, 2, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3002, 1, ByteOrder32.CDAB);
            await WaitUntilAsync(() => { lock (samples) { return samples.Any(s => s.CycleNumber == 2); } }, TimeSpan.FromSeconds(2));
            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            await WaitUntilAsync(() => Volatile.Read(ref sessionCompleteCount) == 2, TimeSpan.FromSeconds(2));

            Assert.Equal(1, sessionStartCount);
            Assert.Equal(1, sessionResumeCount);

            // Pulse 3: D3000 resets to 1 -> starts a brand new session!
            WriteUInt32(dataStore, 3000, 1, ByteOrder32.CDAB);
            WriteInt32(dataStore, 3002, 1, ByteOrder32.CDAB);
            await WaitUntilAsync(() => Volatile.Read(ref sessionStartCount) == 2, TimeSpan.FromSeconds(2));
            WriteInt32(dataStore, 3002, 0, ByteOrder32.CDAB);
            await WaitUntilAsync(() => Volatile.Read(ref sessionCompleteCount) == 3, TimeSpan.FromSeconds(2));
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
        private ushort _rawCycleWord;
        public bool IsConnected { get; private set; }

        public void SetRawCycleWord(ushort word) => _rawCycleWord = word;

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
                else if (addr == 3000 || addr == 3001)
                {
                    values[i] = _rawCycleWord;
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
