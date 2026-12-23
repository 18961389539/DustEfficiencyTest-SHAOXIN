using System.Globalization;
using System.IO;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using DustEfficiencyTest.Wpf.Converters;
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

    [Theory]
    [InlineData(1399, 3)]
    [InlineData(1400, 6)]
    public void MetricCardColumnConverter_SwitchesAtResponsiveBreakpoint(
        double windowWidth,
        int expectedColumns)
    {
        var converter = new WindowWidthToMetricColumnsConverter();

        var columns = converter.Convert(windowWidth, typeof(int), null!, CultureInfo.InvariantCulture);

        Assert.Equal(expectedColumns, columns);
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
        Assert.Equal("真实 PLC", vm.ConnectionModeText);
        Assert.Equal("192.168.6.6:502", vm.ConnectionTargetText);
        Assert.True(vm.IsSettingsConfigurationValid);
        Assert.False(vm.IsSettingsDirty);
        Assert.True(vm.SaveAndApplyConfigCommand.CanExecute(null));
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
        Assert.Equal("D3016", vm.StartPositionChannel.AddressText);
        Assert.Equal("D3018", vm.EndPositionChannel.AddressText);
        Assert.Equal("触发开关 · 1/0", vm.TriggerChannel.MetaText);
        Assert.Equal("曲线编号 · 次", vm.CycleCountChannel.MetaText);
        Assert.Equal("曲线 X 轴 · mm", vm.DistanceChannel.MetaText);
        Assert.Equal("压力曲线 · N", vm.PressureChannel.MetaText);
        Assert.Equal("电压曲线 · V", vm.VoltageChannel.MetaText);
        Assert.Equal("电流曲线 · A", vm.CurrentChannel.MetaText);
        Assert.Equal("功率曲线 · W", vm.PowerChannel.MetaText);
        Assert.Equal("位置过滤下界 · mm", vm.StartPositionChannel.MetaText);
        Assert.Equal("位置过滤上界 · mm", vm.EndPositionChannel.MetaText);

        // 紧凑表格：同一时间只展开一个通道的映射详情
        vm.ToggleChannelDetailsCommand.Execute(vm.DistanceChannel);
        Assert.True(vm.DistanceChannel.IsDetailExpanded);
        Assert.Equal("收起", vm.DistanceChannel.DetailToggleText);
        vm.ToggleChannelDetailsCommand.Execute(vm.PressureChannel);
        Assert.False(vm.DistanceChannel.IsDetailExpanded);
        Assert.Equal("详情", vm.DistanceChannel.DetailToggleText);
        Assert.True(vm.PressureChannel.IsDetailExpanded);
        vm.ToggleChannelDetailsCommand.Execute(vm.PressureChannel);
        Assert.False(vm.PressureChannel.IsDetailExpanded);

        // 恢复默认 PLC 地址与数据类型
        vm.DistanceChannel.AddressText = "D3020";
        vm.DistanceChannel.DataType = PlcDataType.UInt16;
        Assert.True(vm.IsSettingsDirty);
        vm.RestoreDefaultAddressesCommand.Execute(null);
        Assert.Equal("D3004", vm.DistanceChannel.AddressText);
        Assert.Equal(PlcDataType.Int32, vm.DistanceChannel.DataType);
        Assert.False(vm.IsSettingsDirty);
        Assert.Null(vm.GetFirstSettingsError());

        // 导出 / 导入完整 JSON 配置
        var profilePath = Path.Combine(_tempDir, "settings_profile.json");
        dialog.SavePathToReturn = profilePath;
        vm.ExportSettingsProfileCommand.Execute(null);
        Assert.True(File.Exists(profilePath));
        var exportedJson = File.ReadAllText(profilePath);
        Assert.Contains("\"PressureAddress\": \"D3006\"", exportedJson);
        Assert.Contains("Float32", exportedJson);

        vm.IpAddress = "10.0.0.5";
        vm.DistanceChannel.AddressText = "D3020";
        Assert.True(vm.IsSettingsDirty);
        dialog.OpenPathToReturn = profilePath;
        vm.ImportSettingsProfileCommand.Execute(null);
        Assert.Equal("192.168.6.6", vm.IpAddress);
        Assert.Equal("D3004", vm.DistanceChannel.AddressText);
        Assert.False(vm.IsSettingsDirty);
        Assert.Contains("导入配置", vm.SettingsFeedbackMessage);
        Assert.DoesNotContain(PlcDataType.Float32, vm.TriggerChannel.AvailableDataTypes);
        Assert.DoesNotContain(PlcDataType.Float32, vm.CycleCountChannel.AvailableDataTypes);
        Assert.DoesNotContain(PlcDataType.Float32, vm.DistanceChannel.AvailableDataTypes);
        Assert.DoesNotContain(PlcDataType.Float32, vm.StartPositionChannel.AvailableDataTypes);
        Assert.DoesNotContain(PlcDataType.Float32, vm.EndPositionChannel.AvailableDataTypes);
        Assert.Contains(PlcDataType.Float32, vm.PressureChannel.AvailableDataTypes);
        Assert.Contains("mm", vm.PressurePlotModel.Axes[0].Title);
        Assert.Contains("N", vm.PressurePlotModel.Axes[1].Title);
        Assert.Contains("V", vm.VoltagePlotModel.Axes[1].Title);
        Assert.Contains("A", vm.CurrentPlotModel.Axes[1].Title);
        Assert.Contains("W", vm.PowerPlotModel.Axes[1].Title);
        Assert.DoesNotContain("D3004", vm.PressurePlotModel.Axes[0].Title);
        Assert.Contains("D3004", vm.PressurePlotModel.Axes[0].ToolTip);
        Assert.Contains("D3006", vm.PressurePlotModel.Axes[1].ToolTip);

        vm.OpenSettingsCommand.Execute(null);
        Assert.Same(vm, dialog.SettingsDataContext);

        vm.IpAddress = "not-an-ip";
        vm.Port = 70000;
        vm.SlaveId = 0;
        vm.SampleIntervalMs = 10;
        Assert.True(vm.IsSettingsDirty);
        Assert.False(vm.IsSettingsConfigurationValid);
        Assert.Equal(4, vm.SettingsValidationErrorCount);
        Assert.Contains("4 项配置错误", vm.SettingsValidationSummary);
        Assert.True(vm.HasSettingsValidationErrors);
        Assert.False(vm.SaveAndApplyConfigCommand.CanExecute(null));
        Assert.False(vm.TestSettingsConnectionCommand.CanExecute(null));
        Assert.False(vm.TestSettingsReadOnceCommand.CanExecute(null));
        var firstCommunicationError = vm.GetFirstSettingsError();
        Assert.NotNull(firstCommunicationError);
        Assert.Equal(SettingsErrorSection.Communication, firstCommunicationError!.Section);
        Assert.Equal(nameof(MainViewModel.IpAddress), firstCommunicationError.TargetKey);
        vm.RestoreSavedSettings();
        Assert.Equal("192.168.6.6", vm.IpAddress);
        Assert.Equal(502, vm.Port);
        Assert.True(vm.IsSettingsConfigurationValid);
        Assert.False(vm.HasSettingsValidationErrors);
        Assert.Null(vm.GetFirstSettingsError());
        Assert.False(vm.IsSettingsDirty);

        // Modify address on UI ViewModel and verify converter updates live
        vm.DistanceChannel.AddressText = "invalid";
        Assert.False(vm.DistanceChannel.IsValid);
        Assert.Equal(1, vm.SettingsValidationErrorCount);
        Assert.False(vm.SaveAndApplyConfigCommand.CanExecute(null));
        var firstAddressError = vm.GetFirstSettingsError();
        Assert.NotNull(firstAddressError);
        Assert.Equal(SettingsErrorSection.PlcAddress, firstAddressError!.Section);
        Assert.Same(vm.DistanceChannel, firstAddressError.Channel);
        Assert.Contains("吸尘器距离", firstAddressError.Message);

        vm.DistanceChannel.AddressText = "D3020";
        Assert.True(vm.DistanceChannel.IsValid);
        Assert.Null(vm.GetFirstSettingsError());
        Assert.Contains("0x0BCC", vm.DistanceChannel.ModbusMappingText);

        // Restore D3004 and enable simulator mode -> should auto-connect and auto-monitor without manual buttons!
        vm.DistanceChannel.AddressText = "D3004";
        vm.SampleIntervalMs = 30;
        vm.UseSimulator = true;
        Assert.Equal("仿真 PLC", vm.ConnectionModeText);
        Assert.Equal("内置模拟器", vm.ConnectionTargetText);
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);
        Assert.True(vm.SettingsSaveSucceeded);
        Assert.False(vm.IsSettingsDirty);
        Assert.Contains("已保存并应用", vm.SettingsFeedbackMessage);
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(5));

        await vm.TestSettingsConnectionCommand.ExecuteAsync(null);
        Assert.True(vm.SettingsProbeSucceeded);
        Assert.Contains("连接测试成功", vm.SettingsProbeMessage);
        Assert.Equal(AcquisitionState.MonitoringTrigger, vm.AcquisitionState);

        await vm.TestSettingsReadOnceCommand.ExecuteAsync(null);
        Assert.True(vm.SettingsProbeSucceeded);
        Assert.Contains("读取成功", vm.SettingsProbeMessage);
        Assert.Equal(AcquisitionState.MonitoringTrigger, vm.AcquisitionState);
        Assert.True(vm.TriggerChannel.HasProbeResult);
        Assert.Equal("0", vm.TriggerChannel.ProbeValueText);
        Assert.StartsWith("0x", vm.TriggerChannel.ProbeRawText);
        Assert.True(vm.CycleCountChannel.HasProbeResult);
        Assert.Equal("1 次", vm.CycleCountChannel.ProbeValueText);
        Assert.True(vm.PressureChannel.HasProbeResult);
        Assert.Contains("N", vm.PressureChannel.ProbeValueText);
        Assert.Contains("0x", vm.PressureChannel.ProbeRawText);
        Assert.True(vm.EndPositionChannel.HasProbeResult);
        Assert.Equal("440 mm", vm.EndPositionChannel.ProbeValueText);

        // 修改配置后旧的通道试读结果立即失效
        vm.DistanceChannel.AddressText = "D3020";
        Assert.False(vm.DistanceChannel.HasProbeResult);
        Assert.False(vm.PressureChannel.HasProbeResult);
        vm.DistanceChannel.AddressText = "D3004";
        Assert.True(vm.IsSettingsConfigurationValid);
        Assert.Equal(0, vm.SettingsValidationErrorCount);

        // 按通道独立试读：只更新指定通道卡片
        Assert.True(vm.TestChannelReadCommand.CanExecute(vm.PressureChannel));
        await vm.TestChannelReadCommand.ExecuteAsync(vm.PressureChannel);
        Assert.True(vm.PressureChannel.HasProbeResult);
        Assert.False(vm.PressureChannel.IsProbeError);
        Assert.Contains("N", vm.PressureChannel.ProbeValueText);
        Assert.Contains("0x", vm.PressureChannel.ProbeRawText);
        Assert.False(vm.DistanceChannel.HasProbeResult);
        Assert.False(vm.EndPositionChannel.HasProbeResult);
        Assert.False(vm.IsChannelProbeRunning);
        Assert.False(vm.PressureChannel.IsProbing);
        Assert.True(vm.SaveAndApplyConfigCommand.CanExecute(null));

        Assert.True(vm.IsChartEmpty);
        Assert.Equal("等待 PLC 触发", vm.ChartEmptyStateTitle);

        vm.PressurePlotModel.Axes[0].Zoom(100, 240);
        Assert.Equal(100, vm.VoltagePlotModel.Axes[0].ActualMinimum);
        Assert.Equal(240, vm.CurrentPlotModel.Axes[0].ActualMaximum);
        vm.ResetZoomCommand.Execute(null);

        // Start trigger D3002 = 1 with D3000 = 1 -> 1 curve; step D3000 = 2..10 -> 10 curves on same 4 charts!
        vm.SimTriggerOnCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActiveCurveCount == 1 && vm.CurrentCycleNumber == 1, TimeSpan.FromSeconds(3));
        Assert.Single(vm.PressurePlotModel.Series);
        Assert.False(vm.IsChartEmpty);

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

        var reportsDirectory = Path.Combine(_tempDir, "Reports");
        vm.ReportOutputDirectory = reportsDirectory;
        vm.OpenReportAfterExport = true;
        await vm.ExportExcelCommand.ExecuteAsync(null);
        Assert.NotNull(dialog.OpenedFilePath);
        Assert.True(File.Exists(dialog.OpenedFilePath));
        Assert.Equal(reportsDirectory, Path.GetDirectoryName(dialog.OpenedFilePath));
        Assert.StartsWith("Report_", Path.GetFileName(dialog.OpenedFilePath));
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
        Assert.Equal(UiMessageSeverity.Info, vm.StatusSeverity);
        Assert.Contains("已清空曲线视图", vm.StatusMessage);
        Assert.InRange(
            vm.StatusMessageTimestamp,
            DateTime.Now.AddSeconds(-1),
            DateTime.Now.AddSeconds(1));
        Assert.True(vm.AutoScrollActivityLogs);
        Assert.Contains("已清空曲线视图", vm.ActivityLogs[0].Message);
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
        var scale = new FakeScaleReader();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher, scale);
        await vm.InitializeAsync();

        vm.SampleIntervalMs = 20;
        Assert.False(vm.IsSimulationToolsOpen);
        vm.OpenSimulationToolsCommand.Execute(null);
        Assert.True(vm.IsSimulationToolsOpen);
        vm.IsSimulationToolsOpen = false;
        scale.PublishWeight(55.5f);
        await vm.RunAutoSimulationCommand.ExecuteAsync(null);
        Assert.True(vm.IsSimulationToolsOpen);

        await WaitUntilAsync(
            () => vm.HistorySessions.Count == 1 && vm.AcquisitionState == AcquisitionState.MonitoringTrigger,
            TimeSpan.FromSeconds(10));

        Assert.True(vm.UseSimulator);
        Assert.Equal(3, vm.ActiveCurveCount);
        Assert.Equal(3, vm.PressurePlotModel.Series.Count);
        Assert.Equal(3, vm.VoltagePlotModel.Series.Count);
        Assert.Equal(3, vm.CurrentPlotModel.Series.Count);
        Assert.Equal(3, vm.PowerPlotModel.Series.Count);
        Assert.NotNull(vm.LastDataReceivedAt);
        Assert.Equal(0, vm.ReconnectCountdownSeconds);
        vm.UpdateChartHover(200);
        Assert.True(vm.IsChartHoverVisible);
        Assert.NotNull(vm.ChartHoverSample);
        Assert.Contains("距离", vm.ChartHoverSummaryText);
        Assert.Single(vm.PressurePlotModel.Annotations);
        Assert.Single(vm.VoltagePlotModel.Annotations);
        Assert.Single(vm.CurrentPlotModel.Annotations);
        Assert.Single(vm.PowerPlotModel.Annotations);
        vm.ClearChartHover();
        Assert.False(vm.IsChartHoverVisible);
        Assert.Empty(vm.PressurePlotModel.Annotations);
        Assert.All(
            vm.PressurePlotModel.Series.Cast<LineSeries>(),
            s => Assert.All(s.Points, pt => Assert.InRange(pt.X, 21, 439)));
        Assert.Equal(3, vm.HistorySessions[0].CompletedCycleCount);
        Assert.NotEmpty(vm.RecentSamples);
        Assert.All(vm.RecentSamples, sample => Assert.Equal(55.5f, sample.ScaleWeight, precision: 2));
        var (_, persistedSamples) = await repo.GetSessionSamplesAsync(vm.HistorySessions[0].Id);
        Assert.NotEmpty(persistedSamples);
        Assert.All(persistedSamples, sample => Assert.Equal(55.5f, sample.ScaleWeight, precision: 2));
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

        await WaitUntilAsync(() => vm.IsReconnectPending, TimeSpan.FromSeconds(2));
        Assert.InRange(vm.ReconnectCountdownSeconds, 1, 2);
        Assert.Contains("重连", vm.ReconnectCountdownText);

        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(6));
        Assert.True(client.ConnectAttempts >= 2);
        Assert.False(vm.IsReconnectPending);
        await WaitUntilAsync(() => vm.LastDataReceivedAt is not null, TimeSpan.FromSeconds(2));
        Assert.Contains(vm.ActivityLogs, entry => entry.Severity == UiMessageSeverity.Warning);
        vm.SelectedActivityLogFilter = "警告";
        Assert.NotEmpty(vm.VisibleActivityLogs);
        Assert.All(vm.VisibleActivityLogs, entry => Assert.Equal(UiMessageSeverity.Warning, entry.Severity));
    }

    [Fact]
    public async Task ViewModel_HistoryList_FiltersSortsAndMarksLoadedRecord()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();
        var settings = await repo.GetOrCreateSettingsAsync();
        var now = DateTime.Now;

        var oldSession = await repo.CreateSessionAsync(now.AddDays(-20), settings, 3, 10, 400, 408);
        await repo.CompleteSessionAsync(oldSession.Id, now.AddDays(-20).AddMinutes(5), 120, 3, 3);
        var recentSession = await repo.CreateSessionAsync(now.AddDays(-3), settings, 3, 10, 400, 407);
        await repo.CompleteSessionAsync(recentSession.Id, now.AddDays(-3).AddMinutes(5), 100, 3, 3);
        var todaySession = await repo.CreateSessionAsync(now, settings, 3, 10, 400, 409);
        await repo.CompleteSessionAsync(todaySession.Id, now.AddMinutes(5), 140, 3, 3);

        await vm.RefreshHistoryCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.VisibleHistorySessions.Count);
        Assert.Equal(todaySession.Id, vm.VisibleHistorySessions[0].Id);
        Assert.Equal("3/3 条", vm.HistoryResultCountText);

        vm.HistorySearchText = oldSession.SessionName;
        Assert.Single(vm.VisibleHistorySessions);
        Assert.Equal(oldSession.Id, vm.VisibleHistorySessions[0].Id);

        vm.HistorySearchText = string.Empty;
        vm.SelectedHistoryDateFilter = "最近 7 天";
        Assert.Equal(2, vm.VisibleHistorySessions.Count);

        vm.SelectedHistorySortOrder = "最早优先";
        Assert.Equal(recentSession.Id, vm.VisibleHistorySessions[0].Id);

        vm.SelectedHistoryDateFilter = "全部日期";
        Assert.Equal(oldSession.Id, vm.VisibleHistorySessions[0].Id);

        vm.SelectedHistorySession = vm.VisibleHistorySessions.Single(session => session.Id == recentSession.Id);
        Assert.True(vm.HasSelectedHistorySelection);
        await vm.LoadHistorySessionCommand.ExecuteAsync(null);
        Assert.Equal(recentSession.Id, vm.LoadedHistorySessionId);

        vm.HistorySearchText = oldSession.SessionName;
        Assert.Null(vm.SelectedHistorySession);
        Assert.False(vm.HasSelectedHistorySelection);
        Assert.Equal(recentSession.Id, vm.LoadedHistorySessionId);
    }

    [Fact]
    public async Task ViewModel_ThreeStepWeighing_ReadsOnlyFromSerialScale()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var client = new WeighingPlcClient();
        var acq = new DataAcquisitionService(_ => client);
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();
        var scale = new FakeScaleReader();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher, scale);
        await vm.InitializeAsync();
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(4));
        Assert.True(scale.IsConnected);

        Assert.Equal("0/3 已完成", vm.WeighingProgressText);
        Assert.True(vm.IsDustWeightStepCurrent);
        Assert.Equal("待录入", vm.DustWeightSourceText);

        vm.DustWeight = 12.00f;
        Assert.Equal("手工输入", vm.DustWeightSourceText);
        Assert.True(vm.IsBinEmptyWeightStepCurrent);

        // Step 1: serial scale is the only automatic weighing source.
        client.ScaleValue = 999.00f;
        scale.EnqueueWeight(10.00f);
        await vm.WeighDustCommand.ExecuteAsync(null);
        Assert.Equal(10.00f, vm.DustWeight, precision: 2);
        Assert.Equal("串口 COM9", vm.DustWeightSourceText);
        Assert.Equal("✓", vm.DustWeightStepSymbol);
        Assert.True(vm.IsBinEmptyWeightStepCurrent);

        scale.EnqueueWeight(400.00f);
        await vm.WeighBinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(400.00f, vm.BinEmptyWeight, precision: 2);
        Assert.Equal("串口 COM9", vm.BinEmptyWeightSourceText);
        Assert.True(vm.IsBinAfterWeightStepCurrent);

        scale.EnqueueWeight(408.50f);
        await vm.WeighBinAfterCommand.ExecuteAsync(null);
        Assert.Equal(408.50f, vm.BinAfterWeight, precision: 2);

        Assert.True(vm.IsWeighingComplete);
        Assert.Equal("3/3 已完成", vm.WeighingProgressText);
        Assert.Equal("串口 COM9", vm.BinAfterWeightSourceText);
        Assert.Equal(8.50f, vm.EffectiveDustWeight, precision: 2);
        Assert.Equal(85.00f, vm.DustAbilityPercent, precision: 2);
        Assert.Equal("8.50", vm.EffectiveDustWeightResultText);
        Assert.Equal("85.00", vm.DustAbilityPercentResultText);
    }

    [Fact]
    public async Task ViewModel_SwitchesAcrossThreeTestModes_AndUpdatesLabelsAndRecommendedDust()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();

        // Default: Carpet mode (5.3)
        Assert.True(vm.IsCarpetMode);
        Assert.False(vm.IsHardFloorMode);
        Assert.False(vm.IsFloorCreviceMode);
        Assert.True(vm.ShowRecommendedDustWeight);
        Assert.Equal("地毯模式", vm.TestModeDisplayName);
        Assert.Equal("灰尘净重", vm.WeighStep1Label);
        Assert.Equal("尘桶净重", vm.WeighStep2Label);
        Assert.Equal("尘桶吸尘后", vm.WeighStep3Label);
        Assert.Equal(24.50f, vm.CalculatedDustWeight, precision: 2);

        // Switch to HardFloor mode (5.1)
        vm.IsHardFloorMode = true;
        Assert.Equal(TestMode.HardFloor, vm.TestMode);
        Assert.True(vm.ShowRecommendedDustWeight);
        Assert.Equal("硬地板模式", vm.TestModeDisplayName);
        Assert.Equal("撒布灰尘重", vm.WeighStep1Label);
        Assert.Equal("干布净重", vm.WeighStep2Label);
        Assert.Equal("擦拭后干布重", vm.WeighStep3Label);
        Assert.Equal(9.80f, vm.CalculatedDustWeight, precision: 2);

        vm.BinEmptyWeight = 50.00f;
        vm.BinAfterWeight = 50.98f;
        Assert.Equal("—", vm.EffectiveDustWeightResultText);
        vm.DustWeight = 9.80f;
        Assert.Equal("8.82", vm.EffectiveDustWeightResultText);
        Assert.Equal("90.00", vm.DustAbilityPercentResultText);
        Assert.False(vm.HasStandardComplianceNotice);

        vm.AddCurrentTrialCommand.Execute(null);
        Assert.Single(vm.EvaluationTrials);
        Assert.False(vm.MultiTrialEvaluation.IsComplete);
        vm.ClearEvaluationTrialsCommand.Execute(null);
        Assert.Empty(vm.EvaluationTrials);

        // Switch to FloorCrevice mode (5.2)
        vm.IsFloorCreviceMode = true;
        Assert.Equal(TestMode.FloorCrevice, vm.TestMode);
        Assert.False(vm.ShowRecommendedDustWeight);
        Assert.Equal("地板缝模式", vm.TestModeDisplayName);
        Assert.Equal("板条净重", vm.WeighStep1Label);
        Assert.Equal("板条和灰总重", vm.WeighStep2Label);
        Assert.Equal("吸尘后板条重量", vm.WeighStep3Label);

        vm.DustWeight = 500f;
        vm.BinEmptyWeight = 540f;
        vm.BinAfterWeight = 505f;
        Assert.True(vm.HasStandardComplianceNotice);
        Assert.Contains("0.0290～0.0340", vm.StandardComplianceNotice);
    }

    private sealed class FakeScaleReader : IScaleReader
    {
        private readonly Queue<float> _readings = new();

        public bool IsConnected { get; private set; }
        public string? ActivePortName => IsConnected ? "COM9" : null;
        public float? LatestWeight { get; private set; }
        public Exception? ConnectError { get; set; }
        public event EventHandler<ScaleWeightReceivedEventArgs>? WeightReceived;
        public event EventHandler<string>? ErrorOccurred
        {
            add { }
            remove { }
        }

        public void EnqueueWeight(float weight) => _readings.Enqueue(weight);

        public void PublishWeight(float weight)
        {
            LatestWeight = weight;
            WeightReceived?.Invoke(
                this,
                new ScaleWeightReceivedEventArgs(weight, DateTime.Now, "COM9"));
        }

        public Task ConnectAsync(
            string? portName,
            int baudRate,
            CancellationToken cancellationToken = default)
        {
            if (ConnectError is not null)
            {
                throw ConnectError;
            }

            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync()
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public Task<float> ReadWeightAsync(
            int captureMilliseconds,
            CancellationToken cancellationToken = default)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("串口未连接。");
            }
            if (_readings.Count == 0)
            {
                throw new TimeoutException("没有预置称重值。");
            }

            var weight = _readings.Dequeue();
            LatestWeight = weight;
            WeightReceived?.Invoke(
                this,
                new ScaleWeightReceivedEventArgs(weight, DateTime.Now, "COM9"));
            return Task.FromResult(weight);
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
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

    [Fact]
    public async Task ViewModel_ScaleConnectionProbe_ReportsSuccessAndInvalidatesAfterEdit()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var dialog = new FakeDialogService();
        var probeReader = new FakeScaleReader();
        probeReader.EnqueueWeight(12.34f);

        await using var vm = new MainViewModel(
            acq,
            repo,
            new DataExportService(),
            dialog,
            new InlineDispatcherService(),
            scaleReaderFactory: () => probeReader);
        await vm.InitializeAsync();

        vm.RefreshAvailableScalePortsCommand.Execute(null);
        Assert.Equal(SerialScaleReader.GetAvailablePortNames(), vm.AvailableScalePorts.ToArray());
        Assert.False(string.IsNullOrWhiteSpace(vm.AvailableScalePortsSummary));

        Assert.True(vm.TestScaleConnectionCommand.CanExecute(null));
        await vm.TestScaleConnectionCommand.ExecuteAsync(null);
        Assert.True(vm.ScaleProbeHasResult);
        Assert.True(vm.ScaleProbeSucceeded);
        Assert.False(vm.ScaleProbeFailed);
        Assert.False(vm.IsRunningScaleProbe);
        Assert.Contains("读取成功", vm.ScaleProbeMessage);
        Assert.Contains("12.34", vm.ScaleProbeMessage);

        // 修改串口参数后，旧的电子秤测试结果应立即失效
        vm.ScaleBaudRate = 4800;
        Assert.True(vm.IsSettingsDirty);
        Assert.False(vm.ScaleProbeHasResult);
        Assert.False(vm.ScaleProbeSucceeded);
    }

    [Fact]
    public async Task ViewModel_ScaleConnectionProbe_MissingPortShowsFailureMessage()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var dialog = new FakeDialogService();

        await using var vm = new MainViewModel(
            acq,
            repo,
            new DataExportService(),
            dialog,
            new InlineDispatcherService(),
            scaleReaderFactory: () => new FakeScaleReader
            {
                ConnectError = new InvalidOperationException(
                    "配置的串口 COM9 不存在或不可用。当前可用串口：COM1。")
            });
        await vm.InitializeAsync();

        await vm.TestScaleConnectionCommand.ExecuteAsync(null);
        Assert.True(vm.ScaleProbeHasResult);
        Assert.True(vm.ScaleProbeFailed);
        Assert.False(vm.ScaleProbeSucceeded);
        Assert.Contains("失败", vm.ScaleProbeMessage);
        Assert.Contains("COM9", vm.ScaleProbeMessage);
    }

    [Fact]
    public async Task ViewModel_ScaleConnectionProbe_ReusesConnectedMainReader()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var dialog = new FakeDialogService();
        var scale = new FakeScaleReader();
        scale.EnqueueWeight(20.5f);

        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService(), scale);
        await vm.InitializeAsync();

        await vm.TestScaleConnectionCommand.ExecuteAsync(null);
        Assert.True(vm.ScaleProbeSucceeded);
        Assert.Contains("20.50", vm.ScaleProbeMessage);
        Assert.Contains("复用主界面", vm.ScaleProbeMessage);
        Assert.True(scale.IsConnected);
    }

    [Fact]
    public async Task ViewModel_SettingsConfirmations_CancelKeepsCurrentValues()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        vm.DistanceChannel.AddressText = "D3020";
        dialog.ConfirmResult = false;
        vm.RestoreDefaultAddressesCommand.Execute(null);
        Assert.Equal("D3020", vm.DistanceChannel.AddressText);
        Assert.Contains("恢复默认地址", dialog.ConfirmTitles);

        var profilePath = Path.Combine(_tempDir, "cancel_profile.json");
        dialog.SavePathToReturn = profilePath;
        vm.ExportSettingsProfileCommand.Execute(null);
        Assert.True(File.Exists(profilePath));
        dialog.OpenPathToReturn = profilePath;
        vm.ImportSettingsProfileCommand.Execute(null);
        Assert.Contains("导入设置配置", dialog.ConfirmTitles);
        Assert.Equal("D3020", vm.DistanceChannel.AddressText);
        Assert.Contains("取消导入", vm.SettingsFeedbackMessage);

        vm.IpAddress = "10.0.0.5";
        vm.AcquisitionState = AcquisitionState.Acquiring;
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);
        Assert.Contains("中断当前采集", dialog.ConfirmTitles);
        Assert.Equal("10.0.0.5", vm.IpAddress);
        Assert.True(vm.IsSettingsDirty);
        Assert.Contains("取消保存", vm.SettingsFeedbackMessage);
    }

    [Fact]
    public async Task ViewModel_SettingsErrorCounts_TrackEachTabAndErrorList()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        Assert.Equal(0, vm.CommunicationErrorCount);
        Assert.Equal(0, vm.PlcAddressErrorCount);
        Assert.Equal(0, vm.ScaleAndReportErrorCount);
        Assert.False(vm.CommunicationTabHasErrors);
        Assert.False(vm.PlcAddressTabHasErrors);
        Assert.False(vm.ScaleAndReportTabHasErrors);

        vm.IpAddress = "not-an-ip";
        vm.DistanceChannel.AddressText = "INVALID";
        Assert.Equal(1, vm.CommunicationErrorCount);
        Assert.Equal(1, vm.PlcAddressErrorCount);
        Assert.Equal(0, vm.ScaleAndReportErrorCount);
        Assert.True(vm.CommunicationTabHasErrors);
        Assert.True(vm.PlcAddressTabHasErrors);
        Assert.False(vm.ScaleAndReportTabHasErrors);
        Assert.Equal("1", vm.CommunicationErrorBadgeText);
        Assert.Equal("1", vm.PlcAddressErrorBadgeText);

        var errors = vm.GetSettingsErrors();
        Assert.Equal(2, errors.Count);
        Assert.Equal(vm.GetFirstSettingsError()!.TargetKey, errors[0].TargetKey);
        Assert.Equal(nameof(MainViewModel.IpAddress), errors[0].TargetKey);
        Assert.Equal(SettingsErrorSection.PlcAddress, errors[1].Section);

        vm.CreviceLengthMeters = 0f;
        Assert.Equal(1, vm.ScaleAndReportErrorCount);
        Assert.True(vm.ScaleAndReportTabHasErrors);
        Assert.Equal("1", vm.ScaleAndReportErrorBadgeText);
    }

    [Fact]
    public async Task ViewModel_ScaleBaudRateOptions_UseStandardStepsAndKeepCustomValueInRange()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        Assert.Equal(
            new[] { 1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200 },
            vm.ScaleBaudRateOptions.ToArray());

        vm.ScaleBaudRate = 14400;
        Assert.Contains(14400, vm.ScaleBaudRateOptions);
        Assert.False(vm.HasScaleBaudRateValidationError);

        vm.ScaleBaudRate = 115300;
        Assert.True(vm.HasScaleBaudRateValidationError);
        Assert.Contains("1200", vm.ScaleBaudRateValidationMessage);
        Assert.Contains("115200", vm.ScaleBaudRateValidationMessage);
        Assert.DoesNotContain(115300, vm.ScaleBaudRateOptions);
    }

    [Fact]
    public async Task ViewModel_ReportTemplateValidation_AcceptsOnlyExistingXlsx()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();
        Assert.True(vm.IsSettingsConfigurationValid);

        vm.ReportOutputDirectory = _tempDir;
        vm.ReportTemplateFileName = "custom_template.xlsx";
        Assert.True(vm.HasReportTemplateValidationError);
        Assert.Contains("未找到报表模板文件", vm.ReportTemplateValidationMessage);
        Assert.False(vm.IsSettingsConfigurationValid);

        var templatePath = Path.Combine(_tempDir, "custom_template.xlsx");
        File.WriteAllText(templatePath, "placeholder");
        vm.ReportTemplateFileName = templatePath;
        Assert.False(vm.HasReportTemplateValidationError);
        Assert.True(vm.IsSettingsConfigurationValid);

        vm.ReportTemplateFileName = "custom_template.txt";
        File.WriteAllText(Path.Combine(_tempDir, "custom_template.txt"), "placeholder");
        Assert.True(vm.HasReportTemplateValidationError);
        Assert.Contains(".xlsx", vm.ReportTemplateValidationMessage);

        // 输出目录下的相对文件名同样能被找到
        vm.ReportTemplateFileName = "custom_template.xlsx";
        Assert.False(vm.HasReportTemplateValidationError);
        Assert.True(vm.IsSettingsConfigurationValid);

        vm.ReportTemplateFileName = Path.Combine(_tempDir, "missing.xlsx");
        Assert.True(vm.HasReportTemplateValidationError);
        Assert.Contains("未找到报表模板文件", vm.ReportTemplateValidationMessage);
    }

    [Fact]
    public async Task ViewModel_ReportBrowseCommands_UpdatePathsAndOpenDirectory()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        dialog.FolderPathToReturn = _tempDir;
        vm.BrowseReportOutputDirectoryCommand.Execute(null);
        Assert.Equal(_tempDir, vm.ReportOutputDirectory);

        var templatePath = Path.Combine(_tempDir, "picked.xlsx");
        File.WriteAllText(templatePath, "placeholder");
        dialog.OpenPathToReturn = templatePath;
        vm.BrowseReportTemplateFileCommand.Execute(null);
        Assert.Equal(templatePath, vm.ReportTemplateFileName);
        Assert.False(vm.HasReportTemplateValidationError);

        vm.OpenReportOutputDirectoryCommand.Execute(null);
        Assert.Equal(_tempDir, dialog.OpenedFilePath);
        Assert.Contains("已打开报表输出目录", vm.SettingsFeedbackMessage);
    }

    [Fact]
    public async Task ViewModel_SettingsChangeSummary_ShowsAndClearsChanges()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        Assert.Equal(string.Empty, vm.SettingsChangeSummary);
        Assert.Equal(string.Empty, vm.SettingsChangeSummaryFull);

        vm.IpAddress = "10.0.0.5";
        Assert.Contains("PLC IP 地址 192.168.6.6 → 10.0.0.5", vm.SettingsChangeSummary);

        vm.DistanceChannel.AddressText = "D3020";
        Assert.Contains("距离通道地址 D3004 → D3020", vm.SettingsChangeSummaryFull);

        vm.ScalePortName = string.Empty;
        Assert.Contains("电子秤串口 COM2 → 自动选择", vm.SettingsChangeSummaryFull);

        vm.IpAddress = "192.168.6.6";
        vm.DistanceChannel.AddressText = "D3004";
        vm.ScalePortName = "COM2";
        Assert.False(vm.IsSettingsDirty);
        Assert.Equal(string.Empty, vm.SettingsChangeSummary);
        Assert.Equal(string.Empty, vm.SettingsChangeSummaryFull);
    }

    [Fact]
    public async Task ViewModel_ProfileVersion_ExportedAndFutureVersionRejected()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        var profilePath = Path.Combine(_tempDir, "profile.json");
        dialog.SavePathToReturn = profilePath;
        vm.ExportSettingsProfileCommand.Execute(null);
        var json = File.ReadAllText(profilePath);
        Assert.Contains("\"ProfileVersion\": 1", json);

        // 旧版配置（无 ProfileVersion 字段）仍可导入
        var legacyPath = Path.Combine(_tempDir, "legacy.json");
        var legacyLines = File.ReadAllLines(profilePath)
            .Where(line => !line.Contains("\"ProfileVersion\""))
            .ToArray();
        File.WriteAllLines(legacyPath, legacyLines);
        vm.IpAddress = "10.0.0.9";
        dialog.OpenPathToReturn = legacyPath;
        vm.ImportSettingsProfileCommand.Execute(null);
        Assert.Equal("192.168.6.6", vm.IpAddress);
        Assert.Contains("导入配置", vm.SettingsFeedbackMessage);

        // 未知字段被忽略，不影响导入
        var extraPath = Path.Combine(_tempDir, "extra.json");
        File.WriteAllText(
            extraPath,
            json.Replace("\"IpAddress\":", "\"UnknownProperty\": 123,\n  \"IpAddress\":"));
        vm.IpAddress = "10.0.0.7";
        dialog.OpenPathToReturn = extraPath;
        vm.ImportSettingsProfileCommand.Execute(null);
        Assert.Equal("192.168.6.6", vm.IpAddress);

        // 高于当前程序版本的配置被拒绝，且不修改当前内容
        var futurePath = Path.Combine(_tempDir, "future.json");
        File.WriteAllText(futurePath, json.Replace("\"ProfileVersion\": 1", "\"ProfileVersion\": 99"));
        vm.IpAddress = "10.0.0.8";
        dialog.OpenPathToReturn = futurePath;
        vm.ImportSettingsProfileCommand.Execute(null);
        Assert.Equal("10.0.0.8", vm.IpAddress);
        Assert.Contains("导入配置失败", vm.SettingsFeedbackMessage);
        Assert.Contains(dialog.Errors, error => error.Message.Contains("版本"));
    }

    [Fact]
    public async Task ViewModel_SaveAndApplyAndClose_SavesAndRequestsClose()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        var closeRequested = 0;
        vm.SettingsSavedAndCloseRequested += (_, _) => closeRequested++;
        vm.IpAddress = "10.0.0.5";
        Assert.True(vm.SaveAndApplyAndCloseCommand.CanExecute(null));

        await vm.SaveAndApplyAndCloseCommand.ExecuteAsync(null);

        Assert.Equal(1, closeRequested);
        Assert.True(vm.SettingsSaveSucceeded);
        Assert.False(vm.IsSettingsDirty);
        Assert.Equal("10.0.0.5", vm.IpAddress);
        Assert.Equal(string.Empty, vm.SettingsChangeSummary);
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
        public string? OpenPathToReturn { get; set; }
        public string? FolderPathToReturn { get; set; }
        public string? OpenedFilePath { get; private set; }
        public object? SettingsDataContext { get; private set; }
        public bool ConfirmResult { get; set; } = true;
        public List<string> ConfirmTitles { get; } = new();
        public void ShowSettings(object dataContext) => SettingsDataContext = dataContext;
        public string? ShowSaveFileDialog(string title, string filter, string defaultFileName) => SavePathToReturn;
        public string? ShowOpenFileDialog(string title, string filter) => OpenPathToReturn;
        public string? ShowFolderBrowserDialog(string title, string? initialDirectory = null) => FolderPathToReturn;
        public void OpenFile(string filePath) => OpenedFilePath = filePath;
        public void ShowInfo(string title, string message) { }
        public List<(string Title, string Message)> Errors { get; } = new();
        public void ShowError(string title, string message) => Errors.Add((title, message));
        public bool Confirm(string title, string message)
        {
            ConfirmTitles.Add(title);
            return ConfirmResult;
        }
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
