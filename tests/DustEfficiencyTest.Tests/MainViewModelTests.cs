using System.IO;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using DustEfficiencyTest.Wpf.ViewModels;
using Microsoft.EntityFrameworkCore;
using OxyPlot.Series;

namespace DustEfficiencyTest.Tests;

public sealed class MainViewModelTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public MainViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"DustEffVmTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "vm_test.db");
    }

    [Fact]
    public async Task ViewModel_SimulatorLifecycle_UpdatesFourCurvesAndSavesHistory()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();

        // Verify initial Excel configuration & live address conversion
        Assert.Equal("192.168.6.6", vm.IpAddress);
        Assert.Equal(502, vm.Port);
        Assert.Equal(100, vm.SampleIntervalMs);
        Assert.Equal("D3000", vm.CycleCountChannel.AddressText);
        Assert.Contains("0x0BB8", vm.CycleCountChannel.ModbusMappingText);
        Assert.Equal("D3002", vm.TriggerChannel.AddressText);
        Assert.Contains("0x0BBA", vm.TriggerChannel.ModbusMappingText);
        Assert.Equal("D3004", vm.DistanceChannel.AddressText);
        Assert.True(vm.DistanceChannel.IsValid);
        Assert.Contains("0x0BBC", vm.DistanceChannel.ModbusMappingText);
        Assert.Equal("D3006", vm.PressureChannel.AddressText);
        Assert.Equal("D3008", vm.VoltageChannel.AddressText);
        Assert.Equal("D3010", vm.CurrentChannel.AddressText);
        Assert.Equal("D3012", vm.PowerChannel.AddressText);
        Assert.Equal("D3014", vm.ScaleChannel.AddressText);
        Assert.Equal("D3016", vm.StartPositionChannel.AddressText);
        Assert.Equal("D3018", vm.EndPositionChannel.AddressText);

        vm.OpenSettingsCommand.Execute(null);
        Assert.Same(vm, dialog.SettingsDataContext);

        vm.IpAddress = "10.0.0.88";
        vm.RestoreSavedSettings();
        Assert.Equal("192.168.6.6", vm.IpAddress);

        // Modify address on UI ViewModel and verify converter updates live
        vm.DistanceChannel.AddressText = "D3020";
        Assert.True(vm.DistanceChannel.IsValid);
        Assert.Contains("0x0BCC", vm.DistanceChannel.ModbusMappingText);

        // Restore D3004 and enable simulator mode -> should auto-connect and auto-monitor without manual buttons!
        vm.DistanceChannel.AddressText = "D3004";
        vm.SampleIntervalMs = 30;
        vm.UseSimulator = true;
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(5));

        // Start trigger D3002 = 1 with D3000 = 1 -> 1 curve; step D3000 = 2..10 -> 10 curves on same 4 charts!
        vm.SimTriggerOnCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActiveCurveCount == 1 && vm.CurrentCycleNumber == 1, TimeSpan.FromSeconds(3));
        Assert.Single(vm.PressurePlotModel.Series);

        for (var cycle = 2; cycle <= 10; cycle++)
        {
            vm.SimNextCycleCommand.Execute(null);
            await WaitUntilAsync(
                () => vm.ActiveCurveCount == cycle && vm.CurrentCycleNumber == cycle,
                TimeSpan.FromSeconds(3));
        }

        Assert.Equal(10, vm.PressurePlotModel.Series.Count);
        Assert.Equal(10, vm.VoltagePlotModel.Series.Count);
        Assert.Equal(10, vm.CurrentPlotModel.Series.Count);
        Assert.Equal(10, vm.PowerPlotModel.Series.Count);
        Assert.All(vm.PressurePlotModel.Series.Cast<LineSeries>(), series => Assert.NotEmpty(series.Points));

        // End trigger D3002 = 0 -> saves all 10 curves in 1 session
        vm.SimTriggerOffCommand.Execute(null);
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger && vm.HistorySessions.Count == 1, TimeSpan.FromSeconds(3));

        Assert.Single(vm.HistorySessions);
        Assert.Equal(10, vm.HistorySessions[0].TargetCycleCount);
        Assert.Equal(10, vm.HistorySessions[0].CompletedCycleCount);
        Assert.True(vm.HistorySessions[0].SampleCount >= 10);

        // Verify export command produces CSV
        dialog.SavePathToReturn = Path.Combine(_tempDir, "vm_export.csv");
        await vm.ExportCsvCommand.ExecuteAsync(null);
        Assert.True(File.Exists(dialog.SavePathToReturn));
    }

    [Fact]
    public async Task ViewModel_CurveDisplay_FiltersPointsStrictlyBetweenStartAndEndPosition()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var client = new PositionRangePlcClient();
        var acq = new DataAcquisitionService(_ => client);
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        vm.SampleIntervalMs = 25;
        await vm.InitializeAsync();
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);

        // Auto-connect + auto-monitor feeds distances: 20, 50, 100, 200, 300, 350 with Start=50, End=300
        await WaitUntilAsync(() => vm.CollectedSampleCount >= 6, TimeSpan.FromSeconds(5));
        client.SetTrigger(0);
        await WaitUntilAsync(() => vm.HistorySessions.Count == 1, TimeSpan.FromSeconds(3));

        // Live curves must contain ONLY distances strictly > 50 and < 300 (i.e. 100 and 200)
        var liveXs = ((LineSeries)vm.PressurePlotModel.Series[0]).Points.Select(p => (int)p.X).ToArray();
        Assert.Equal(new[] { 100, 200 }, liveXs);
        Assert.Equal(new[] { 100, 200 }, ((LineSeries)vm.VoltagePlotModel.Series[0]).Points.Select(p => (int)p.X).ToArray());
        Assert.Equal(new[] { 100, 200 }, ((LineSeries)vm.CurrentPlotModel.Series[0]).Points.Select(p => (int)p.X).ToArray());
        Assert.Equal(new[] { 100, 200 }, ((LineSeries)vm.PowerPlotModel.Series[0]).Points.Select(p => (int)p.X).ToArray());

        // Reload from EF Core history -> filtering must also apply cleanly
        vm.ClearChartsCommand.Execute(null);
        vm.SelectedHistorySession = vm.HistorySessions[0];
        await vm.LoadHistorySessionCommand.ExecuteAsync(null);
        var replayedXs = ((LineSeries)vm.PressurePlotModel.Series[0]).Points.Select(p => (int)p.X).ToArray();
        Assert.Equal(new[] { 100, 200 }, replayedXs);
    }

    [Fact]
    public async Task ViewModel_AutoSimulationCommand_CompletesThreeCyclesWithFilteredCurves()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();

        vm.SampleIntervalMs = 20;
        await vm.RunAutoSimulationCommand.ExecuteAsync(null);

        await WaitUntilAsync(
            () => vm.HistorySessions.Count == 1 && vm.AcquisitionState == AcquisitionState.MonitoringTrigger,
            TimeSpan.FromSeconds(10));

        Assert.True(vm.UseSimulator);
        Assert.Equal(3, vm.ActiveCurveCount);
        Assert.Equal(3, vm.PressurePlotModel.Series.Count);
        Assert.Equal(3, vm.VoltagePlotModel.Series.Count);
        Assert.Equal(3, vm.CurrentPlotModel.Series.Count);
        Assert.Equal(3, vm.PowerPlotModel.Series.Count);
        Assert.All(
            vm.PressurePlotModel.Series.Cast<LineSeries>(),
            s => Assert.All(s.Points, pt => Assert.InRange(pt.X, 21, 439)));
        Assert.Equal(3, vm.HistorySessions[0].CompletedCycleCount);
    }

    [Fact]
    public async Task ViewModel_AutoReconnect_RecoversWithoutModalErrorWhenPlcComesOnline()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var client = new FlakyOncePlcClient();
        var acq = new DataAcquisitionService(_ => client);
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();

        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(6));
        Assert.True(client.ConnectAttempts >= 2);
    }

    [Fact]
    public async Task ViewModel_ThreeStepWeighing_SupportsTbdFallbackAndCustomPlcAddresses()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var client = new WeighingPlcClient();
        var acq = new DataAcquisitionService(_ => client);
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(4));

        // Optional TBD addresses default to empty and remain valid
        Assert.True(vm.DustWeightChannel.IsValid);
        Assert.True(vm.BinEmptyWeightChannel.IsValid);
        Assert.True(vm.BinAfterWeightChannel.IsValid);
        Assert.Contains("待定", vm.DustWeightChannel.ModbusMappingText);

        // Step 1: TBD address -> reads D3014 electronic scale (10.00 g)
        client.ScaleValue = 10.00f;
        await vm.WeighDustCommand.ExecuteAsync(null);
        Assert.Equal(10.00f, vm.DustWeight, precision: 2);

        // Step 2: custom PLC address D3020 -> reads 400.00 g
        vm.BinEmptyWeightChannel.AddressText = "D3020";
        Assert.True(vm.BinEmptyWeightChannel.IsValid);
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(4));
        client.CustomBinEmptyValue = 400.00f;
        await vm.WeighBinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(400.00f, vm.BinEmptyWeight, precision: 2);

        // Step 3: TBD address -> reads D3014 electronic scale (408.50 g)
        client.ScaleValue = 408.50f;
        await vm.WeighBinAfterCommand.ExecuteAsync(null);
        Assert.Equal(408.50f, vm.BinAfterWeight, precision: 2);

        Assert.Equal(8.50f, vm.EffectiveDustWeight, precision: 2);
        Assert.Equal(85.00f, vm.DustAbilityPercent, precision: 2);
    }

    private sealed class WeighingPlcClient : IPlcClient
    {
        public float ScaleValue { get; set; }
        public float CustomBinEmptyValue { get; set; }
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
            void WriteFloat(ushort addr, float val)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeFloat32(val, ByteOrder32.CDAB);
                var offset = addr - startAddress;
                if (offset >= 0 && offset + 1 < numberOfPoints)
                {
                    result[offset] = r0;
                    result[offset + 1] = r1;
                }
            }

            WriteFloat(3014, ScaleValue);
            WriteFloat(3020, CustomBinEmptyValue);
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

    private sealed class FlakyOncePlcClient : IPlcClient
    {
        public int ConnectAttempts { get; private set; }
        public bool IsConnected { get; private set; }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            ConnectAttempts++;
            if (ConnectAttempts == 1)
            {
                throw new IOException("模拟PLC尚未上电");
            }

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
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ushort[numberOfPoints]);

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

    private sealed class PositionRangePlcClient : IPlcClient
    {
        private readonly int[] _distances = { 20, 50, 100, 200, 300, 350 };
        private int _index;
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
            void WriteInt32(ushort regAddr, int val)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeInt32(val, ByteOrder32.CDAB);
                SetReg(regAddr, r0);
                SetReg((ushort)(regAddr + 1), r1);
            }
            void WriteFloat(ushort regAddr, float val)
            {
                var (r0, r1) = RegisterValueDecoder.EncodeFloat32(val, ByteOrder32.CDAB);
                SetReg(regAddr, r0);
                SetReg((ushort)(regAddr + 1), r1);
            }
            void SetReg(ushort regAddr, ushort val)
            {
                var offset = regAddr - startAddress;
                if (offset >= 0 && offset < numberOfPoints)
                {
                    result[offset] = val;
                }
            }

            WriteInt32(3000, 1); // CycleCount = 1
            WriteInt32(3002, _trigger); // Trigger

            if (startAddress <= 3004 && startAddress + numberOfPoints > 3005)
            {
                var dist = _distances[Math.Min(_index, _distances.Length - 1)];
                if (_index < _distances.Length)
                {
                    _index++;
                }
                WriteInt32(3004, dist);
                WriteFloat(3006, 120f + dist * 0.1f);
                WriteFloat(3008, 220f);
                WriteFloat(3010, 8.5f);
                WriteFloat(3012, 1.87f);
                WriteFloat(3014, 15.2f);
                WriteInt32(3016, 50); // StartPosition = 50
                WriteInt32(3018, 300); // EndPosition = 300
            }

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

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class InlineDispatcherService : IDispatcherService
    {
        public void Invoke(Action action) => action();

        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDialogService : IDialogService
    {
        public string? SavePathToReturn { get; set; }
        public object? SettingsDataContext { get; private set; }
        public void ShowSettings(object dataContext) => SettingsDataContext = dataContext;
        public string? ShowSaveFileDialog(string title, string filter, string defaultFileName) => SavePathToReturn;
        public void ShowInfo(string title, string message) { }
        public void ShowError(string title, string message) => throw new InvalidOperationException($"Unexpected dialog error: {title} - {message}");
        public bool Confirm(string title, string message) => true;
    }

    private sealed class TestDbContextFactory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;

        public TestDbContextFactory(string dbPath)
        {
            _options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
        }

        public AppDbContext CreateDbContext() => new(_options);
    }
}
