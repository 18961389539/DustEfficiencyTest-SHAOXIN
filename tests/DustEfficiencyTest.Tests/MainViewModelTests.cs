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
using OxyPlot;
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

    [Theory]
    [InlineData("Pressure", "Pressure", "恢复")]
    [InlineData("Voltage", "Pressure", "填充")]
    [InlineData(null, "Power", "填充")]
    public void PlotFillButtonTextConverter_ReflectsExpandedState(
        string? expandedPlotKey,
        string plotKey,
        string expectedText)
    {
        var converter = new PlotFillButtonTextConverter();

        var text = converter.Convert(expandedPlotKey!, typeof(string), plotKey, CultureInfo.InvariantCulture);

        Assert.Equal(expectedText, text);
    }

    [Fact]
    public async Task ViewModel_TogglePlotFillCommand_ExpandsAndRestoresSinglePlot()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        Assert.Null(vm.ExpandedPlotKey);
        Assert.False(vm.IsAnyPlotExpanded);

        vm.TogglePlotFillCommand.Execute(MainViewModel.PowerPlotKey);
        Assert.Equal(MainViewModel.PowerPlotKey, vm.ExpandedPlotKey);
        Assert.True(vm.IsPowerPlotExpanded);
        Assert.True(vm.IsAnyPlotExpanded);
        Assert.False(vm.IsPressurePlotExpanded);

        vm.TogglePlotFillCommand.Execute(MainViewModel.PressurePlotKey);
        Assert.True(vm.IsPressurePlotExpanded);
        Assert.False(vm.IsPowerPlotExpanded);

        vm.TogglePlotFillCommand.Execute(MainViewModel.PressurePlotKey);
        Assert.Null(vm.ExpandedPlotKey);
        Assert.False(vm.IsAnyPlotExpanded);
    }

    [Fact]
    public async Task ViewModel_SimulatorLifecycle_UpdatesCurvesAndSavesHistory()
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
        Assert.Equal(20, vm.SampleIntervalMs);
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
        Assert.Equal("D3034", vm.ForceDirectionChannel.AddressText);
        Assert.Equal("D100", vm.AshSpreadStartChannel.AddressText);
        Assert.Equal("D200", vm.AshSpreadEndChannel.AddressText);
        Assert.Equal("D250", vm.AshSpreadCountChannel.AddressText);
        Assert.Equal("D400", vm.AshPressStartChannel.AddressText);
        Assert.Equal("D450", vm.AshPressEndChannel.AddressText);
        Assert.Equal("D500", vm.AshPressCountChannel.AddressText);
        Assert.Equal("触发开关 · 1 开始 / 0 停止", vm.TriggerChannel.MetaText);
        Assert.Equal("逐次递增 · 归零开启新测试 · 次", vm.CycleCountChannel.MetaText);
        Assert.Equal("曲线 X 轴 · mm", vm.DistanceChannel.MetaText);
        Assert.Equal("压力曲线 · N", vm.PressureChannel.MetaText);
        Assert.Equal("电压采集 · V", vm.VoltageChannel.MetaText);
        Assert.Equal("电流采集 · A", vm.CurrentChannel.MetaText);
        Assert.Equal("功率曲线 · W", vm.PowerChannel.MetaText);
        Assert.Equal("有效区间下界 · mm", vm.StartPositionChannel.MetaText);
        Assert.Equal("有效区间上界 · mm", vm.EndPositionChannel.MetaText);
        Assert.Equal("1 推力 / 2 拉力 · 区分曲线", vm.ForceDirectionChannel.MetaText);
        Assert.Equal("程序信息 · 起点 · mm", vm.AshSpreadStartChannel.MetaText);
        Assert.Equal("程序信息 · 终点 · mm", vm.AshSpreadEndChannel.MetaText);
        Assert.Equal("程序信息 · 独立计数 · 次", vm.AshSpreadCountChannel.MetaText);
        Assert.Equal("程序信息 · 起点 · mm", vm.AshPressStartChannel.MetaText);
        Assert.Equal("程序信息 · 终点 · mm", vm.AshPressEndChannel.MetaText);
        Assert.Equal("程序信息 · 独立计数 · 次", vm.AshPressCountChannel.MetaText);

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
        vm.ForceDirectionChannel.AddressText = "D3040";
        Assert.True(vm.IsSettingsDirty);
        vm.RestoreDefaultAddressesCommand.Execute(null);
        Assert.Equal("D3034", vm.ForceDirectionChannel.AddressText);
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
        Assert.Contains("W", vm.PowerPlotModel.Axes[1].Title);
        Assert.DoesNotContain("D3004", vm.PressurePlotModel.Axes[0].Title);
        Assert.Contains("D3004", vm.PressurePlotModel.Axes[0].ToolTip);
        Assert.Contains("D3006", vm.PressurePlotModel.Axes[1].ToolTip);

        dialog.PasswordResult = false;
        vm.OpenSettingsCommand.Execute(null);
        Assert.Null(dialog.SettingsDataContext);
        Assert.Single(dialog.PasswordPrompts);
        Assert.Equal("123456", dialog.PasswordPrompts[0].ExpectedPassword);

        dialog.PasswordResult = true;
        vm.OpenSettingsCommand.Execute(null);
        Assert.Same(vm, dialog.SettingsDataContext);
        Assert.Equal(2, dialog.PasswordPrompts.Count);

        vm.IpAddress = "not-an-ip";
        vm.Port = 70000;
        vm.SlaveId = 0;
        Assert.True(vm.IsSettingsDirty);
        Assert.False(vm.IsSettingsConfigurationValid);
        Assert.Equal(3, vm.SettingsValidationErrorCount);
        Assert.Contains("3 项配置错误", vm.SettingsValidationSummary);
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
        Assert.Contains("吸灰器距离", firstAddressError.Message);

        vm.DistanceChannel.AddressText = "D3020";
        Assert.True(vm.DistanceChannel.IsValid);
        Assert.Null(vm.GetFirstSettingsError());
        Assert.Contains("0x0BCC", vm.DistanceChannel.ModbusMappingText);

        // Restore D3004 and enable simulator mode -> should auto-connect and auto-monitor without manual buttons!
        vm.DistanceChannel.AddressText = "D3004";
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
        Assert.True(vm.ForceDirectionChannel.HasProbeResult);
        Assert.Equal("1（推力）", vm.ForceDirectionChannel.ProbeValueText);
        Assert.Contains("施力方向=推力", vm.SettingsProbeMessage);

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
        Assert.Equal(100, vm.PowerPlotModel.Axes[0].ActualMinimum);
        Assert.Equal(240, vm.PowerPlotModel.Axes[0].ActualMaximum);
        vm.ResetZoomCommand.Execute(null);

        // Start trigger D3002 = 1 with D3000 = 1 -> 1 cycle split into push (solid) and pull (dashed) 2 curves;
        // step D3000 = 2..10 -> 20 curves on both charts!
        vm.SimTriggerOnCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActiveCurveCount == 2 && vm.CurrentCycleNumber == 1, TimeSpan.FromSeconds(10));
        Assert.Equal(2, vm.PressurePlotModel.Series.Count);
        var pushSeries = vm.PressurePlotModel.Series.Cast<LineSeries>().Single(s => s.Title == "第 1 次 · 推力");
        var pullSeries = vm.PressurePlotModel.Series.Cast<LineSeries>().Single(s => s.Title == "第 1 次 · 拉力");
        Assert.Equal(LineStyle.Solid, pushSeries.LineStyle);
        Assert.Equal(LineStyle.Dash, pullSeries.LineStyle);
        Assert.All(pushSeries.Points, point => Assert.InRange(point.X, 20, 230));
        Assert.All(pullSeries.Points, point => Assert.InRange(point.X, 240, 440));
        Assert.False(vm.IsChartEmpty);

        for (var cycle = 2; cycle <= 10; cycle++)
        {
            vm.SimNextCycleCommand.Execute(null);
            await WaitUntilAsync(
                () => vm.ActiveCurveCount == cycle * 2 && vm.CurrentCycleNumber == cycle,
                TimeSpan.FromSeconds(20));
        }

        Assert.Equal(20, vm.PressurePlotModel.Series.Count);
        Assert.Equal(20, vm.PowerPlotModel.Series.Count);
        Assert.All(vm.PressurePlotModel.Series.Cast<LineSeries>(), series => Assert.NotEmpty(series.Points));

        // End trigger D3002 = 0 -> saves all 10 curves in 1 session
        vm.SimTriggerOffCommand.Execute(null);
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger && vm.HistorySessions.Count == 1, TimeSpan.FromSeconds(10));

        Assert.Single(vm.HistorySessions);
        Assert.Equal(10, vm.HistorySessions[0].TargetCycleCount);
        Assert.Equal(10, vm.HistorySessions[0].CompletedCycleCount);
        Assert.True(vm.HistorySessions[0].SampleCount >= 10);

        var reportsDirectory = Path.Combine(_tempDir, "Reports");
        vm.ReportOutputDirectory = reportsDirectory;
        vm.OpenReportAfterExport = true;
        dialog.Infos.Clear();
        await vm.ExportExcelCommand.ExecuteAsync(null);
        Assert.NotNull(dialog.OpenedFilePath);
        Assert.True(File.Exists(dialog.OpenedFilePath));
        Assert.Equal(reportsDirectory, Path.GetDirectoryName(dialog.OpenedFilePath));
        Assert.StartsWith("Report_", Path.GetFileName(dialog.OpenedFilePath));
        // 自动打开报表时沿用原有行为（不再额外弹提示）；关闭自动打开时给出导出成功提示
        Assert.Empty(dialog.Infos);

        vm.OpenReportAfterExport = false;
        dialog.Infos.Clear();
        await vm.ExportExcelCommand.ExecuteAsync(null);
        Assert.Contains(dialog.Infos, info => info.Title == "导出成功");
        Assert.Contains(dialog.Infos, info => info.Message.Contains(reportsDirectory));

        // 导出 PDF：生成 .pdf 文件，自动打开时直接打开，关闭时弹成功提示
        vm.OpenReportAfterExport = true;
        dialog.Infos.Clear();
        dialog.OpenedFilePath = null;
        await vm.ExportPdfCommand.ExecuteAsync(null);
        Assert.NotNull(dialog.OpenedFilePath);
        Assert.EndsWith(".pdf", dialog.OpenedFilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(reportsDirectory, Path.GetDirectoryName(dialog.OpenedFilePath));
        Assert.True(File.Exists(dialog.OpenedFilePath));
        Assert.Equal("%PDF-", File.ReadAllText(dialog.OpenedFilePath, System.Text.Encoding.ASCII).Substring(0, 5));
        Assert.Empty(dialog.Infos);

        vm.OpenReportAfterExport = false;
        dialog.Infos.Clear();
        await vm.ExportPdfCommand.ExecuteAsync(null);
        Assert.Contains(dialog.Infos, info => info.Title == "导出成功");
        Assert.Contains(dialog.Infos, info => info.Message.Contains("PDF 报表已导出"));
        Assert.Contains(dialog.Infos, info => info.Message.Contains(reportsDirectory));
    }

    [Fact]
    public async Task ViewModel_DefaultReportOutputDirectory_IsDesktop()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        Assert.Equal(desktop, ReportOutputDefaults.DefaultDirectory);
        Assert.Equal(desktop, vm.ReportOutputDirectory);

        // 报表输出目录留空时，浏览框的初始目录与校验提示都仍指向桌面
        vm.ReportOutputDirectory = "   ";
        Assert.True(vm.HasReportOutputValidationError);
        vm.BrowseReportOutputDirectoryCommand.Execute(null);
        Assert.Equal(desktop, dialog.LastFolderBrowserInitialDirectory);
    }

    [Fact]
    public async Task ViewModel_CurveDisplay_TreatsPositiveDistanceAsValid()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var client = new PositionRangePlcClient();
        var acq = new DataAcquisitionService(_ => client);
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);

        // 固定 100 ms 采样：先采满一轮（100→1300 ms，共 13 点）才会发布采样点；
        // 距离序列循环包含 0 / -5 等无效值，且 PLC 起止位置为 50~300；有效判定为 距离 > 0 且落在起止位置区间内。
        await WaitUntilAsync(
            () => vm.CollectedSampleCount >= DataAcquisitionService.SamplesPerRound,
            TimeSpan.FromSeconds(6));
        client.SetTrigger(0);
        await WaitUntilAsync(
            () => vm.AcquisitionState != AcquisitionState.Acquiring
                  && vm.HistorySessions.Count >= 1
                  && vm.HistorySessions[0].SampleCount >= DataAcquisitionService.SamplesPerRound,
            TimeSpan.FromSeconds(5));

        var liveXs = ((LineSeries)vm.PressurePlotModel.Series[0]).Points.Select(p => (int)p.X).ToArray();
        Assert.NotEmpty(liveXs);
        Assert.All(liveXs, x => Assert.True(x > 0));
        Assert.Contains(100, liveXs);
        Assert.Equal(liveXs, ((LineSeries)vm.PowerPlotModel.Series[0]).Points.Select(p => (int)p.X).ToArray());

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
        // 实时曲线使用 20 ms 显示流，历史回放使用 100 ms 表格样本，两者都只包含有效区间内的点
        var replayedXs = ((LineSeries)vm.PressurePlotModel.Series[0]).Points.Select(p => (int)p.X).ToArray();
        Assert.NotEmpty(replayedXs);
        Assert.All(replayedXs, x => Assert.True(x > 0));
        Assert.True(liveXs.Length >= replayedXs.Length);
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

        Assert.False(vm.IsSimulationToolsOpen);
        vm.OpenSimulationToolsCommand.Execute(null);
        Assert.True(vm.IsSimulationToolsOpen);
        vm.IsSimulationToolsOpen = false;
        scale.PublishWeight(55.5f);
        await vm.RunAutoSimulationCommand.ExecuteAsync(null);
        Assert.True(vm.IsSimulationToolsOpen);

        await WaitUntilAsync(
            () => vm.HistorySessions.Count == 1 && vm.AcquisitionState == AcquisitionState.MonitoringTrigger,
            TimeSpan.FromSeconds(25));

        Assert.True(vm.UseSimulator);
        // 每次采集模拟前半程推力、后半程拉力，各自成一条曲线：3 次 = 6 条曲线
        Assert.Equal(6, vm.ActiveCurveCount);
        Assert.Equal(6, vm.PressurePlotModel.Series.Count);
        Assert.Equal(6, vm.PowerPlotModel.Series.Count);
        Assert.Contains(vm.PressurePlotModel.Series.Cast<LineSeries>(), s => s.Title == "第 1 次 · 推力");
        Assert.Contains(vm.PressurePlotModel.Series.Cast<LineSeries>(), s => s.Title == "第 1 次 · 拉力");
        Assert.NotNull(vm.LastDataReceivedAt);
        Assert.Equal(0, vm.ReconnectCountdownSeconds);
        vm.UpdateChartHover(200);
        Assert.True(vm.IsChartHoverVisible);
        Assert.NotNull(vm.ChartHoverSample);
        Assert.Contains("距离", vm.ChartHoverSummaryText);
        Assert.Contains("推力", vm.ChartHoverSummaryText);
        Assert.Single(vm.PressurePlotModel.Annotations);
        Assert.Single(vm.PowerPlotModel.Annotations);
        vm.ClearChartHover();
        Assert.False(vm.IsChartHoverVisible);
        Assert.Empty(vm.PressurePlotModel.Annotations);
        Assert.All(
            vm.PressurePlotModel.Series.Cast<LineSeries>(),
            s => Assert.All(s.Points, pt => Assert.True(pt.X > 0)));
        Assert.Equal(3, vm.HistorySessions[0].CompletedCycleCount);
        Assert.NotEmpty(vm.RecentSamples);
        Assert.All(vm.RecentSamples, sample => Assert.Equal(55.5f, sample.ScaleWeight, precision: 2));
        var (_, persistedSamples) = await repo.GetSessionSamplesAsync(vm.HistorySessions[0].Id);
        Assert.NotEmpty(persistedSamples);
        Assert.All(persistedSamples, sample => Assert.Equal(55.5f, sample.ScaleWeight, precision: 2));
        // 施力方向随采样点落库：推力段位于前半程，拉力段位于后半程
        Assert.Contains(persistedSamples, sample => sample.ForceDirection == ForceDirection.Push);
        Assert.Contains(persistedSamples, sample => sample.ForceDirection == ForceDirection.Pull);
        Assert.All(persistedSamples, sample => Assert.NotEqual(ForceDirection.Unknown, sample.ForceDirection));
        Assert.All(persistedSamples.Where(sample => sample.ForceDirection == ForceDirection.Push), sample => Assert.True(sample.Distance <= 230));
        Assert.All(persistedSamples.Where(sample => sample.ForceDirection == ForceDirection.Pull), sample => Assert.True(sample.Distance > 230));
        Assert.Contains(vm.RecentSamples, sample => sample.ForceDirectionText == "推力");
        Assert.Contains(vm.RecentSamples, sample => sample.ForceDirectionText == "拉力");
    }

    [Fact]
    public async Task ViewModel_KeepsCurvesWhenIdleCycleCountResetsToZero_AndClearsWhenNextTriggerStartsNewTest()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();
        vm.UseSimulator = true;
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(5));

        vm.SimTriggerOnCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActiveCurveCount == 2, TimeSpan.FromSeconds(10));
        vm.SimNextCycleCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActiveCurveCount == 4, TimeSpan.FromSeconds(10));
        Assert.Equal(4, vm.PressurePlotModel.Series.Count);

        vm.SimTriggerOffCommand.Execute(null);
        await WaitUntilAsync(
            () => vm.AcquisitionState == AcquisitionState.MonitoringTrigger && vm.HistorySessions.Count == 1,
            TimeSpan.FromSeconds(10));
        Assert.Equal(4, vm.ActiveCurveCount);

        // 空闲时 PLC 次数归零：不清空，保留曲线供查看和导出。
        acq.SetSimulatorCycleCount(0);
        await Task.Delay(400);
        Assert.Equal(4, vm.ActiveCurveCount);
        Assert.Equal(4, vm.PressurePlotModel.Series.Count);
        Assert.Equal(4, vm.PowerPlotModel.Series.Count);
        Assert.True(vm.CollectedSampleCount > 0);

        // 下一次读取到采集触发条件（新测试开始）：清空旧曲线并重新采集。
        vm.SimTriggerOnCommand.Execute(null);
        await WaitUntilAsync(
            () => vm.TargetCycleCount == 1 && vm.ActiveCurveCount == 2,
            TimeSpan.FromSeconds(10));

        Assert.Equal(2, vm.PressurePlotModel.Series.Count);
        Assert.Equal(2, vm.PowerPlotModel.Series.Count);
        Assert.Equal(1, vm.CurrentCycleNumber);
        Assert.Equal(0, vm.CompletedCycleCount);
        vm.SimTriggerOffCommand.Execute(null);
    }

    [Fact]
    public async Task ViewModel_LiveMetricCards_RefreshWhileIdleMonitoring_WithoutAddingCurves()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher);
        await vm.InitializeAsync();
        vm.UseSimulator = true;
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);

        // 未触发采集时，6 个读数卡片也应随每次轮询实时刷新
        await WaitUntilAsync(
            () => vm.AcquisitionState == AcquisitionState.MonitoringTrigger
                && vm.LatestPressure > 0
                && vm.LatestVoltage > 0
                && vm.LatestCurrent > 0
                && vm.LatestPower > 0,
            TimeSpan.FromSeconds(5));

        Assert.Equal(20, vm.LatestStartPosition);
        Assert.Equal(440, vm.LatestEndPosition);
        Assert.InRange(vm.LatestDistance, 20, 440);
        Assert.Equal(0, vm.ActiveCurveCount);
        Assert.Empty(vm.RecentSamples);
        Assert.Equal(0, vm.CollectedSampleCount);
        Assert.Empty(vm.PressurePlotModel.Series);

        // 触发后曲线和采样点才开始产生（模拟器一次采集分推力/拉力两段）
        vm.SimTriggerOnCommand.Execute(null);
        await WaitUntilAsync(
            () => vm.ActiveCurveCount == 2 && vm.RecentSamples.Count > 0,
            TimeSpan.FromSeconds(10));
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
    public async Task ViewModel_MainHistoryLimitsToRecentTen_WhileHistoryPageShowsAll()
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
        var baseTime = DateTime.Now.AddDays(-20);

        var created = new List<TestSessionSummary>();
        for (var i = 0; i < 15; i++)
        {
            var start = baseTime.AddDays(i).AddHours(1);
            var session = await repo.CreateSessionAsync(start, settings, 1, 10, 400, 408);
            await repo.CompleteSessionAsync(session.Id, start.AddMinutes(5), 2, 1, 1);
            created.Add(session);
        }

        var oldest = created[0];
        await repo.AddMeasurementBatchAsync(oldest.Id,
        [
            new MeasurementSample(0, oldest.StartTime, 0, 1, 100, 10f, 20f, 1f, 20f),
            new MeasurementSample(1, oldest.StartTime.AddMilliseconds(100), 100, 1, 200, 12f, 21f, 1.1f, 23f)
        ]);

        await vm.RefreshHistoryCommand.ExecuteAsync(null);

        Assert.Equal(10, vm.VisibleHistorySessions.Count);
        Assert.Equal("10/10 条", vm.HistoryResultCountText);
        Assert.True(vm.HasMoreHistoryThanMainLimit);
        Assert.Equal(created[14].Id, vm.VisibleHistorySessions[0].Id);
        Assert.Equal(created[5].Id, vm.VisibleHistorySessions[9].Id);

        vm.SelectedHistorySortOrder = "最早优先";
        Assert.Equal(created[5].Id, vm.VisibleHistorySessions[0].Id);
        vm.SelectedHistorySortOrder = "最新优先";
        vm.HistorySearchText = oldest.SessionName;
        Assert.Empty(vm.VisibleHistorySessions);
        vm.HistorySearchText = string.Empty;

        vm.OpenHistoryDataCommand.Execute(null);
        Assert.Equal(1, dialog.HistoryDataOpenCount);

        using var historyVm = new HistoryViewModel(repo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();
        Assert.Equal(15, historyVm.AllSessions.Count);
        Assert.Equal(15, historyVm.VisibleSessions.Count);

        historyVm.SearchText = oldest.SessionName;
        Assert.Single(historyVm.VisibleSessions);
        historyVm.SelectedSession = historyVm.VisibleSessions[0];
        await WaitUntilAsync(() => historyVm.SelectedSamples.Count == 2, TimeSpan.FromSeconds(3));

        await historyVm.LoadSelectedSessionCommand.ExecuteAsync(null);
        Assert.Equal(oldest.Id, vm.LoadedHistorySessionId);

        historyVm.AddSelectedTrialCommand.Execute(null);
        Assert.Single(vm.EvaluationTrials);

        await historyVm.DeleteSelectedSessionCommand.ExecuteAsync(null);
        Assert.Equal(14, historyVm.AllSessions.Count);
        Assert.Equal(10, vm.VisibleHistorySessions.Count);
        Assert.Null(vm.LoadedHistorySessionId);
    }

    [Fact]
    public async Task HistoryViewModel_FiltersStatisticsAndSorting_WorkOnAllSessions()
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

        var carpetHigh = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 11, 1, 10, 0, 0), TestMode.Carpet, 408);
        var hardFloorLow = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 10, 10, 0, 0), TestMode.HardFloor, 404);
        var creviceMid = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 20, 10, 0, 0), TestMode.FloorCrevice, 406);
        var carpetLowMid = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 24, 10, 0, 0), TestMode.Carpet, 405);

        await repo.AddMeasurementBatchAsync(carpetHigh.Id,
        [
            new MeasurementSample(0, carpetHigh.StartTime, 0, 1, 100, 10f, 20f, 1f, 20f),
            new MeasurementSample(1, carpetHigh.StartTime.AddMilliseconds(100), 100, 1, 200, 12f, 21f, 1.1f, 23f)
        ]);

        using var historyVm = new HistoryViewModel(repo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();

        Assert.Equal(4, historyVm.AllSessions.Count);
        Assert.Contains("共 4 条", historyVm.StatisticsText);
        Assert.Contains("平均除尘能力", historyVm.StatisticsText);
        Assert.Contains("中位", historyVm.StatisticsText);
        Assert.Contains("地毯 2 · 硬地板 1 · 地板缝 1", historyVm.ModeBreakdownText);
        // 3 条模式趋势线 + 1 条平均参考线
        Assert.Equal(4, historyVm.TrendPlotModel!.Series.Count);

        historyVm.CustomStartDate = new DateTime(2026, 12, 10);
        Assert.Equal(3, historyVm.VisibleSessions.Count);
        historyVm.CustomEndDate = new DateTime(2026, 12, 20);
        Assert.Equal(2, historyVm.VisibleSessions.Count);
        Assert.Contains(hardFloorLow.Id, historyVm.VisibleSessions.Select(item => item.Id));
        Assert.Contains(creviceMid.Id, historyVm.VisibleSessions.Select(item => item.Id));

        historyVm.SelectedModeFilter = "地毯模式";
        Assert.Empty(historyVm.VisibleSessions);
        historyVm.ResetFiltersCommand.Execute(null);
        Assert.Equal(4, historyVm.VisibleSessions.Count);

        historyVm.OnlyWithSamples = true;
        Assert.Single(historyVm.VisibleSessions);
        Assert.Equal(carpetHigh.Id, historyVm.VisibleSessions[0].Id);
        historyVm.ResetFiltersCommand.Execute(null);

        historyVm.SelectedSortOrder = "除尘能力高→低";
        Assert.Equal(carpetHigh.Id, historyVm.VisibleSessions[0].Id);
        Assert.Equal(creviceMid.Id, historyVm.VisibleSessions[^1].Id);

        historyVm.MinDustAbilityText = "60";
        historyVm.MaxDustAbilityText = "80";
        Assert.Equal(2, historyVm.VisibleSessions.Count);
        Assert.Equal(2, historyVm.FilteredCount);
        Assert.Equal(2, historyVm.FilteredSampleCount);
        Assert.True(historyVm.MaxDustAbility >= 79.9 && historyVm.MaxDustAbility <= 80.1);
        Assert.True(historyVm.MinDustAbility >= 59.9 && historyVm.MinDustAbility <= 60.1);

        historyVm.ResetFiltersCommand.Execute(null);
        historyVm.SearchText = carpetLowMid.SessionName;
        Assert.Single(historyVm.VisibleSessions);
        Assert.Equal(carpetLowMid.Id, historyVm.VisibleSessions[0].Id);
        historyVm.ResetFiltersCommand.Execute(null);
        Assert.Equal(4, historyVm.VisibleSessions.Count);

        historyVm.SearchText = "不存在的记录名";
        Assert.Empty(historyVm.VisibleSessions);
        Assert.Equal("当前筛选结果为空", historyVm.StatisticsText);
        Assert.Empty(historyVm.TrendPlotModel!.Series.OfType<LineSeries>().SelectMany(s => s.Points));
    }

    [Fact]
    public async Task HistoryViewModel_CancelDeleteAndCancelExport_ReportCancelledStatus()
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
        var first = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), TestMode.Carpet, 408);
        var second = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), TestMode.Carpet, 408);
        await repo.AddMeasurementBatchAsync(first.Id,
        [
            new MeasurementSample(0, first.StartTime, 0, 1, 100, 10f, 20f, 1f, 20f)
        ]);

        using var historyVm = new HistoryViewModel(repo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();
        historyVm.SelectedSession = historyVm.VisibleSessions.First(item => item.Id == first.Id);
        await WaitUntilAsync(() => historyVm.SelectedSamples.Count == 1, TimeSpan.FromSeconds(3));

        dialog.ConfirmResult = false;
        await historyVm.DeleteSelectedSessionCommand.ExecuteAsync(null);
        Assert.Contains("已取消删除", historyVm.StatusMessage);
        Assert.Equal(2, historyVm.AllSessions.Count);

        historyVm.SyncSelectedSessions(historyVm.VisibleSessions.ToList());
        var confirmCountBefore = dialog.ConfirmTitles.Count;
        await historyVm.BatchDeleteCommand.ExecuteAsync(null);
        Assert.Equal(confirmCountBefore + 1, dialog.ConfirmTitles.Count);
        Assert.Equal("确认批量删除", dialog.ConfirmTitles[^1]);
        Assert.Contains("已取消批量删除", historyVm.StatusMessage);
        Assert.Equal(2, historyVm.AllSessions.Count);
        Assert.Contains(second.Id, historyVm.AllSessions.Select(item => item.Id));
    }

    [Fact]
    public async Task HistoryViewModel_BatchOperationsAndSamplePaging_WorkTogether()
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
        var first = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), TestMode.Carpet, 408);
        var second = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), TestMode.Carpet, 406);
        var third = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 22, 9, 0, 0), TestMode.Carpet, 405);

        var manySamples = Enumerable.Range(0, 1200)
            .Select(i => new MeasurementSample(i, first.StartTime.AddMilliseconds(i), i, 1, 100, 10f, 20f, 1f, 20f, StartPosition: 0, EndPosition: 1000))
            .ToList();
        await repo.AddMeasurementBatchAsync(first.Id, manySamples);
        await repo.AddMeasurementBatchAsync(second.Id,
        [
            new MeasurementSample(0, second.StartTime, 0, 1, 100, 10f, 20f, 1f, 20f, StartPosition: 0, EndPosition: 1000),
            new MeasurementSample(1, second.StartTime.AddMilliseconds(100), 100, 1, 200, 12f, 21f, 1.1f, 23f, StartPosition: 0, EndPosition: 1000),
            new MeasurementSample(2, second.StartTime.AddMilliseconds(200), 200, 1, 300, 14f, 22f, 1.2f, 26f, StartPosition: 0, EndPosition: 1000),
            new MeasurementSample(3, second.StartTime.AddMilliseconds(300), 300, 1, 400, 16f, 23f, 1.3f, 29f, StartPosition: 0, EndPosition: 1000),
            new MeasurementSample(4, second.StartTime.AddMilliseconds(400), 400, 1, 500, 18f, 24f, 1.4f, 32f, StartPosition: 0, EndPosition: 1000)
        ]);

        using var historyVm = new HistoryViewModel(repo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();
        historyVm.SelectedSession = historyVm.VisibleSessions.First(item => item.Id == first.Id);
        await WaitUntilAsync(() => historyVm.SelectedSamples.Count == 200, TimeSpan.FromSeconds(5));

        Assert.Equal(3, historyVm.SamplePageCount);
        Assert.Equal(3, historyVm.SamplePageNumber);
        Assert.False(historyVm.CanNextSamplePage);
        Assert.True(historyVm.CanPreviousSamplePage);

        historyVm.PrevSamplePageCommand.Execute(null);
        Assert.Equal(500, historyVm.SelectedSamples.Count);
        Assert.Equal(2, historyVm.SamplePageNumber);

        historyVm.ToggleShowAllSamplesCommand.Execute(null);
        Assert.Equal(1200, historyVm.SelectedSamples.Count);
        Assert.Equal("恢复分页", historyVm.ShowAllSamplesButtonText);

        var selected = historyVm.VisibleSessions.Where(item => item.Id == first.Id || item.Id == second.Id).ToList();
        historyVm.SyncSelectedSessions(selected);
        Assert.True(historyVm.HasBatchSelection);

        historyVm.BatchAddTrialsCommand.Execute(null);
        Assert.Equal(2, vm.EvaluationTrials.Count);

        dialog.ConfirmResult = true;
        var confirmCountBefore = dialog.ConfirmTitles.Count;
        await historyVm.BatchDeleteCommand.ExecuteAsync(null);
        Assert.Equal(confirmCountBefore + 1, dialog.ConfirmTitles.Count);
        Assert.Equal("确认批量删除", dialog.ConfirmTitles[^1]);
        Assert.Single(historyVm.AllSessions);
        Assert.Equal(third.Id, historyVm.AllSessions[0].Id);
        Assert.Contains("已批量删除 2 条", historyVm.StatusMessage);
    }

    [Fact]
    public async Task HistoryViewModel_Refresh_PreservesSelectionAndSamples()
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
        var first = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), TestMode.Carpet, 408);
        await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), TestMode.Carpet, 405);
        await repo.AddMeasurementBatchAsync(first.Id,
        [
            new MeasurementSample(0, first.StartTime, 0, 1, 100, 10f, 20f, 1f, 20f),
            new MeasurementSample(1, first.StartTime.AddMilliseconds(100), 100, 1, 200, 12f, 21f, 1.1f, 23f)
        ]);

        using var historyVm = new HistoryViewModel(repo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();
        historyVm.SelectedSession = historyVm.VisibleSessions.First(item => item.Id == first.Id);
        await WaitUntilAsync(() => historyVm.SelectedSamples.Count == 2, TimeSpan.FromSeconds(3));

        await historyVm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(first.Id, historyVm.SelectedSession?.Id);
        Assert.Equal(2, historyVm.SelectedSamples.Count);
        Assert.Contains("已读取全部历史记录", historyVm.StatusMessage);
    }

    [Fact]
    public async Task HistoryViewModel_ColumnSortingMedianAndLoadedMarkers_StayInSync()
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
        var high = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), TestMode.Carpet, 408);
        var mid = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), TestMode.HardFloor, 406);
        var low = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 22, 9, 0, 0), TestMode.FloorCrevice, 404);

        using var historyVm = new HistoryViewModel(repo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();

        Assert.Contains("中位", historyVm.StatisticsText);
        Assert.True(historyVm.MedianDustAbility > historyVm.MinDustAbility
                    && historyVm.MedianDustAbility < historyVm.MaxDustAbility);
        Assert.Contains(historyVm.TrendPlotModel!.Series,
            series => series.Title.StartsWith("平均", StringComparison.Ordinal));
        Assert.Contains(historyVm.TrendPlotModel.Series.OfType<LineSeries>(),
            series => series.Tag is int[] ids && ids.Contains(high.Id));

        // 列头排序与下拉框双向联动，重复点击同列切换升/降序
        historyVm.ApplyColumnSort("DustAbilityPercent");
        Assert.Equal("除尘能力高→低", historyVm.SelectedSortOrder);
        Assert.Equal(high.Id, historyVm.VisibleSessions[0].Id);
        historyVm.ApplyColumnSort("DustAbilityPercent");
        Assert.Equal("除尘能力低→高", historyVm.SelectedSortOrder);
        Assert.Equal(low.Id, historyVm.VisibleSessions[0].Id);
        historyVm.ApplyColumnSort("StartTime");
        Assert.Equal("最新优先", historyVm.SelectedSortOrder);
        historyVm.ApplyColumnSort("SampleCount");
        Assert.Equal("采样点多→少", historyVm.SelectedSortOrder);
        historyVm.ApplyColumnSort("SessionName");
        Assert.Equal("名称 A→Z", historyVm.SelectedSortOrder);

        // 单选不显示批量工具条，多选才显示
        historyVm.SyncSelectedSessions([historyVm.VisibleSessions[0]]);
        Assert.False(historyVm.HasBatchSelection);
        historyVm.SyncSelectedSessions(historyVm.VisibleSessions.Take(2));
        Assert.True(historyVm.HasBatchSelection);

        // 趋势点定位 & 主界面曲线加载标记
        var navigatedIds = new List<int>();
        historyVm.SessionNavigateRequested += (_, id) => navigatedIds.Add(id);
        Assert.True(historyVm.SelectSessionById(mid.Id));
        Assert.Equal(mid.Id, navigatedIds[^1]);
        Assert.False(historyVm.SelectSessionById(-1));

        Assert.True(await vm.LoadHistorySessionByIdAsync(mid.Id));
        Assert.Equal(mid.Id, historyVm.LoadedSessionId);
        Assert.True(historyVm.IsCurrentSessionLoadedInMain);
        historyVm.SelectSessionById(high.Id);
        Assert.False(historyVm.IsCurrentSessionLoadedInMain);
    }

    [Fact]
    public async Task HistoryViewModel_StaleSampleLoad_IsDiscardedAfterRapidSelectionChanges()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var gatedRepo = new GatedSampleRepository(repo);
        var acq = new DataAcquisitionService(_ => new SimulatedPlcClient());
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, gatedRepo, export, dialog, dispatcher);
        await vm.InitializeAsync();
        var settings = await repo.GetOrCreateSettingsAsync();
        var first = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), TestMode.Carpet, 408);
        var second = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), TestMode.Carpet, 406);

        await repo.AddMeasurementBatchAsync(first.Id,
        [
            new MeasurementSample(0, first.StartTime, 0, 1, 100, 10f, 20f, 1f, 20f),
            new MeasurementSample(1, first.StartTime.AddMilliseconds(100), 100, 1, 200, 12f, 21f, 1.1f, 23f),
            new MeasurementSample(2, first.StartTime.AddMilliseconds(200), 200, 1, 300, 14f, 22f, 1.2f, 26f)
        ]);
        await repo.AddMeasurementBatchAsync(second.Id,
            Enumerable.Range(0, 5)
                .Select(i => new MeasurementSample(i, second.StartTime.AddMilliseconds(i), i, 1, 100, 10f, 20f, 1f, 20f))
                .ToList());

        using var historyVm = new HistoryViewModel(gatedRepo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();
        var firstItem = historyVm.VisibleSessions.First(item => item.Id == first.Id);
        var secondItem = historyVm.VisibleSessions.First(item => item.Id == second.Id);

        // 第一次读取 second 时暂停在旧快照上，模拟慢查询返回过期数据
        gatedRepo.GateSessionId = second.Id;
        gatedRepo.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        historyVm.SelectedSession = secondItem;
        await gatedRepo.GateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await repo.AddMeasurementBatchAsync(second.Id,
            Enumerable.Range(5, 2)
                .Select(i => new MeasurementSample(i, second.StartTime.AddMilliseconds(i), i, 1, 100, 10f, 20f, 1f, 20f))
                .ToList());

        historyVm.SelectedSession = firstItem;
        await WaitUntilAsync(() => historyVm.SelectedSamples.Count == 3, TimeSpan.FromSeconds(3));

        historyVm.SelectedSession = secondItem;
        await WaitUntilAsync(() => historyVm.SelectedSamples.Count == 7, TimeSpan.FromSeconds(3));

        // 放行旧查询，不能覆盖最新的 7 个采样点
        gatedRepo.Gate.SetResult();
        await Task.Delay(80);
        Assert.Equal(second.Id, historyVm.SelectedSession?.Id);
        Assert.Equal(7, historyVm.SelectedSamples.Count);
    }

    [Fact]
    public async Task HistoryViewModel_SampleRangeFilterAndPageJump_WorkTogether()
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
        var session = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 22, 9, 0, 0), TestMode.Carpet, 406);

        // 1200 点中隔点距离 > 0（有效），隔点距离 = 0（无效），共 600 个有效点
        var samples = Enumerable.Range(0, 1200)
            .Select(i => new MeasurementSample(
                i, session.StartTime.AddMilliseconds(i), i, 1,
                i % 2 == 0 ? 100 : 0, 10f, 20f, 1f, 20f,
                StartPosition: 20, EndPosition: 440))
            .ToList();
        await repo.AddMeasurementBatchAsync(session.Id, samples);

        using var historyVm = new HistoryViewModel(repo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();
        historyVm.SelectedSession = historyVm.VisibleSessions[0];
        await WaitUntilAsync(() => historyVm.SelectedSamples.Count == 200, TimeSpan.FromSeconds(5));

        Assert.Equal(3, historyVm.SamplePageCount);
        Assert.Equal(3, historyVm.SamplePageNumber);
        historyVm.FirstSamplePageCommand.Execute(null);
        Assert.Equal(1, historyVm.SamplePageNumber);
        Assert.Equal(500, historyVm.SelectedSamples.Count);
        historyVm.LastSamplePageCommand.Execute(null);
        Assert.Equal(3, historyVm.SamplePageNumber);
        Assert.Equal(200, historyVm.SelectedSamples.Count);

        historyVm.OnlyInRangeSamples = true;
        Assert.Equal(2, historyVm.SamplePageCount);
        Assert.Equal(2, historyVm.SamplePageNumber);
        Assert.Equal(100, historyVm.SelectedSamples.Count);
        Assert.All(historyVm.SelectedSamples, sample => Assert.True(sample.IsInPositionRange));
        Assert.Contains("有效采样点 600 点", historyVm.SampleCountText);

        historyVm.OnlyInRangeSamples = false;
        Assert.Equal(3, historyVm.SamplePageCount);
        Assert.Equal(200, historyVm.SelectedSamples.Count);
    }

    [Fact]
    public async Task HistoryViewModel_FilterValidationDeviationAndSelectAll_ReportCorrectState()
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
        var high = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), TestMode.Carpet, 408);
        var mid = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), TestMode.Carpet, 406);
        var low = await CreateHistorySessionAsync(repo, settings, new DateTime(2026, 12, 22, 9, 0, 0), TestMode.Carpet, 404);

        using var historyVm = new HistoryViewModel(repo, vm, dialog, dispatcher);
        await historyVm.InitializeAsync();

        historyVm.SelectSessionById(high.Id);
        Assert.StartsWith("+", historyVm.SelectedSessionDeviationText);
        Assert.True(historyVm.SelectedSessionDeviationIsPositive);
        historyVm.SelectSessionById(low.Id);
        Assert.StartsWith("-", historyVm.SelectedSessionDeviationText);
        Assert.False(historyVm.SelectedSessionDeviationIsPositive);
        historyVm.SelectSessionById(mid.Id);

        historyVm.MinDustAbilityText = "abc";
        Assert.True(historyVm.HasFilterValidationWarning);
        Assert.Contains("最小除尘能力", historyVm.FilterValidationText);
        historyVm.MinDustAbilityText = string.Empty;
        historyVm.CustomStartDate = new DateTime(2026, 12, 25);
        historyVm.CustomEndDate = new DateTime(2026, 12, 20);
        Assert.Contains("开始日期晚于结束日期", historyVm.FilterValidationText);
        historyVm.ResetFiltersCommand.Execute(null);

        historyVm.SelectAllVisibleSessions();
        Assert.True(historyVm.HasBatchSelection);
        Assert.Equal(historyVm.VisibleSessions.Count, historyVm.SelectedSessions.Count);
        historyVm.ClearSelectedSessions();
        Assert.False(historyVm.HasBatchSelection);
        Assert.Empty(historyVm.SelectedSessions);

        historyVm.OnlyInRangeSamples = true;
        historyVm.ResetFiltersCommand.Execute(null);
        Assert.False(historyVm.HasFilterValidationWarning);
        Assert.False(historyVm.OnlyInRangeSamples);
        Assert.Equal(3, historyVm.VisibleSessions.Count);
    }

    private static async Task<TestSessionSummary> CreateHistorySessionAsync(
        TestDataRepository repo,
        AcquisitionSettings settings,
        DateTime startTime,
        TestMode mode,
        float binAfterWeight)
    {
        var modeSettings = settings.Clone();
        modeSettings.TestMode = mode;
        var session = await repo.CreateSessionAsync(
            startTime, modeSettings, 1, 10, 400, binAfterWeight);
        await repo.CompleteSessionAsync(session.Id, startTime.AddMinutes(5), 0, 1, 1);
        return session;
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
        Assert.Equal(string.Empty, vm.DustWeightSourceText);
        Assert.Equal("✓", vm.DustWeightStepSymbol);
        Assert.True(vm.IsBinEmptyWeightStepCurrent);

        scale.EnqueueWeight(400.00f);
        await vm.WeighBinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(400.00f, vm.BinEmptyWeight, precision: 2);
        Assert.Equal(string.Empty, vm.BinEmptyWeightSourceText);
        Assert.True(vm.IsBinAfterWeightStepCurrent);

        scale.EnqueueWeight(408.50f);
        await vm.WeighBinAfterCommand.ExecuteAsync(null);
        Assert.Equal(408.50f, vm.BinAfterWeight, precision: 2);

        Assert.True(vm.IsWeighingComplete);
        Assert.Equal("3/3 已完成", vm.WeighingProgressText);
        Assert.Equal(string.Empty, vm.BinAfterWeightSourceText);
        Assert.Equal(8.50f, vm.EffectiveDustWeight, precision: 2);
        Assert.Equal(85.00f, vm.DustAbilityPercent, precision: 2);
        Assert.Equal("8.50", vm.EffectiveDustWeightResultText);
        Assert.Equal("85.00", vm.DustAbilityPercentResultText);
    }

    [Fact]
    public async Task ViewModel_WeighingRead_DisablesFurtherClicksUntilFinished()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var client = new WeighingPlcClient();
        var acq = new DataAcquisitionService(_ => client);
        var export = new DataExportService();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();
        var scale = new FakeScaleReader();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scale.ReadGate = gate;
        scale.EnqueueWeight(10.00f);
        scale.EnqueueWeight(20.00f);

        await using var vm = new MainViewModel(acq, repo, export, dialog, dispatcher, scale);
        await vm.InitializeAsync();
        await WaitUntilAsync(() => vm.AcquisitionState == AcquisitionState.MonitoringTrigger, TimeSpan.FromSeconds(4));

        var firstRead = vm.WeighDustCommand.ExecuteAsync(null);
        Assert.True(vm.IsReadingScaleWeight);
        Assert.False(vm.WeighDustCommand.CanExecute(null));
        Assert.False(vm.WeighBinEmptyCommand.CanExecute(null));
        Assert.False(vm.WeighBinAfterCommand.CanExecute(null));

        // 读取未结束时再次触发其它读取入口应被忽略，且不会消耗下一份称重值。
        await vm.WeighBinEmptyCommand.ExecuteAsync(null);
        Assert.True(vm.IsReadingScaleWeight);
        Assert.Equal(0f, vm.BinEmptyWeight, precision: 2);

        gate.SetResult();
        await firstRead;

        Assert.False(vm.IsReadingScaleWeight);
        Assert.Equal(10.00f, vm.DustWeight, precision: 2);
        Assert.Equal(0f, vm.BinEmptyWeight, precision: 2);
        Assert.True(vm.WeighDustCommand.CanExecute(null));
        Assert.True(vm.WeighBinEmptyCommand.CanExecute(null));
        Assert.True(vm.WeighBinAfterCommand.CanExecute(null));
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
        Assert.Equal("尘桶吸灰后", vm.WeighStep3Label);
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
        Assert.Equal("吸灰后板条重量", vm.WeighStep3Label);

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

        public TaskCompletionSource? ReadGate { get; set; }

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

        public async Task<float> ReadWeightAsync(
            int captureMilliseconds,
            CancellationToken cancellationToken = default)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("串口未连接。");
            }

            var gate = ReadGate;
            if (gate is not null)
            {
                await gate.Task.ConfigureAwait(false);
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
            return weight;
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
        // 前几拍含 0 / -5 等无效值，随后在 50~300 mm 有效区间内持续前进，足以形成完整单程计时
        private readonly int[] _distances = { 0, -5, 20, 50 };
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
                var dist = _index < _distances.Length
                    ? _distances[_index]
                    : 60 + (_index % 40) * 5;
                _index++;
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
    public async Task ViewModel_DiscardSettingsChanges_RestoresSavedValuesAfterConfirmation()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var dialog = new FakeDialogService();
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        Assert.False(vm.DiscardSettingsChangesCommand.CanExecute(null));

        var originalOperator = vm.ReportOperator;
        vm.IpAddress = "10.0.0.9";
        vm.Port = 60000;
        vm.SlaveId = 3;
        vm.DistanceChannel.AddressText = "D3020";
        vm.ReportOperator = "OP77";
        Assert.True(vm.IsSettingsDirty);
        Assert.True(vm.DiscardSettingsChangesCommand.CanExecute(null));

        vm.DiscardSettingsChangesCommand.Execute(null);

        Assert.Contains("放弃未保存的修改", dialog.ConfirmTitles);
        Assert.Equal("192.168.6.6", vm.IpAddress);
        Assert.Equal(502, vm.Port);
        Assert.Equal(1, vm.SlaveId);
        Assert.Equal("D3004", vm.DistanceChannel.AddressText);
        Assert.Equal(PlcDataType.Int32, vm.DistanceChannel.DataType);
        Assert.Equal(originalOperator, vm.ReportOperator);
        Assert.False(vm.IsSettingsDirty);
        Assert.False(vm.DiscardSettingsChangesCommand.CanExecute(null));
        Assert.Null(vm.GetFirstSettingsError());
        Assert.Contains("已放弃未保存的修改", vm.SettingsFeedbackMessage);
    }

    [Fact]
    public async Task ViewModel_DiscardSettingsChanges_CancelledConfirmationKeepsEdits()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var dialog = new FakeDialogService { ConfirmResult = false };
        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, new InlineDispatcherService());
        await vm.InitializeAsync();

        vm.IpAddress = "10.0.0.9";
        vm.ReportOperator = "OP77";
        Assert.True(vm.IsSettingsDirty);

        vm.DiscardSettingsChangesCommand.Execute(null);

        Assert.Contains("放弃未保存的修改", dialog.ConfirmTitles);
        Assert.Equal("10.0.0.9", vm.IpAddress);
        Assert.Equal("OP77", vm.ReportOperator);
        Assert.True(vm.IsSettingsDirty);
        Assert.True(vm.DiscardSettingsChangesCommand.CanExecute(null));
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

        // 报表输出/模板校验已归入“报表设置”页（ReportInfo），不再计入“电子秤与测试参数”页
        vm.ReportTemplateFileName = "bad.txt";
        Assert.Equal(1, vm.ScaleAndReportErrorCount);
        Assert.Equal(1, vm.ReportInfoErrorCount);
        Assert.True(vm.ReportInfoTabHasErrors);
        Assert.Equal("1", vm.ReportInfoErrorBadgeText);
        var reportTemplateError = vm.GetSettingsErrors()
            .Single(e => e.TargetKey == nameof(MainViewModel.ReportTemplateFileName));
        Assert.Equal(SettingsErrorSection.ReportInfo, reportTemplateError.Section);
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
        Assert.Contains("吸灰器距离地址 D3004 → D3020", vm.SettingsChangeSummaryFull);

        vm.AshSpreadCountChannel.AddressText = "D260";
        Assert.Contains("撒灰次数地址 D250 → D260", vm.SettingsChangeSummaryFull);

        vm.ForceDirectionChannel.AddressText = "D3040";
        Assert.Contains("施力方向地址 D3034 → D3040", vm.SettingsChangeSummaryFull);

        vm.ScalePortName = string.Empty;
        Assert.Contains("电子秤串口 COM2 → 自动选择", vm.SettingsChangeSummaryFull);

        vm.IpAddress = "192.168.6.6";
        vm.DistanceChannel.AddressText = "D3004";
        vm.AshSpreadCountChannel.AddressText = "D250";
        vm.ForceDirectionChannel.AddressText = "D3034";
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

    [Fact]
    public async Task ViewModel_PositionDecimalPlaces_AreIndependentPerProgramAndPersisted()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        var acq = new DataAcquisitionService(useSim => useSim ? new SimulatedPlcClient() : new NModbusTcpClient());
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var vm = new MainViewModel(acq, repo, new DataExportService(), dialog, dispatcher);
        await vm.InitializeAsync();

        Assert.Equal(0, vm.PositionDecimalPlaces);
        Assert.Equal(0, vm.AshSpreadDecimalPlaces);
        Assert.Equal(0, vm.AshPressDecimalPlaces);
        Assert.Equal(5, vm.PositionDecimalPlaceOptions.Count);
        vm.PositionDecimalPlaces = 2;
        vm.AshSpreadDecimalPlaces = 1;
        vm.AshPressDecimalPlaces = 3;
        Assert.True(vm.IsSettingsDirty);
        Assert.Contains("吸灰小数位", vm.SettingsChangeSummary);
        Assert.Contains("撒灰小数位", vm.SettingsChangeSummary);
        Assert.Contains("压灰小数位", vm.SettingsChangeSummary);
        foreach (var channel in new[] { vm.DistanceChannel, vm.StartPositionChannel, vm.EndPositionChannel })
        {
            Assert.True(channel.UseFixedPointScaling);
            Assert.Equal(2, channel.DisplayDecimalPlaces);
        }
        foreach (var channel in new[] { vm.AshSpreadStartChannel, vm.AshSpreadEndChannel })
        {
            Assert.True(channel.UseFixedPointScaling);
            Assert.Equal(1, channel.DisplayDecimalPlaces);
        }
        foreach (var channel in new[] { vm.AshPressStartChannel, vm.AshPressEndChannel })
        {
            Assert.True(channel.UseFixedPointScaling);
            Assert.Equal(3, channel.DisplayDecimalPlaces);
        }
        Assert.False(vm.AshSpreadStartChannel.DisplayDecimalPlaces == vm.AshPressStartChannel.DisplayDecimalPlaces);

        vm.UseSimulator = true;
        await vm.SaveAndApplyConfigCommand.ExecuteAsync(null);
        Assert.True(vm.SettingsSaveSucceeded);
        var saved = await repo.GetOrCreateSettingsAsync();
        Assert.Equal(2, saved.PositionDecimalPlaces);
        Assert.Equal(1, saved.AshSpreadDecimalPlaces);
        Assert.Equal(3, saved.AshPressDecimalPlaces);
        Assert.Equal("D100", saved.AshSpreadStartAddress);
        Assert.Equal("D200", saved.AshSpreadEndAddress);
        Assert.Equal("D400", saved.AshPressStartAddress);
        Assert.Equal("D450", saved.AshPressEndAddress);
        Assert.Equal("D250", saved.AshSpreadCountAddress);
        Assert.Equal(PlcDataType.UInt32, saved.AshSpreadCountDataType);
        Assert.Equal("D500", saved.AshPressCountAddress);
        Assert.Equal(PlcDataType.UInt32, saved.AshPressCountDataType);

        await vm.TestSettingsReadOnceCommand.ExecuteAsync(null);
        Assert.True(vm.SettingsProbeSucceeded);
        Assert.Equal("20.00 mm", vm.DistanceChannel.ProbeValueText);
        Assert.Equal("20.00 mm", vm.StartPositionChannel.ProbeValueText);
        Assert.Equal("440.00 mm", vm.EndPositionChannel.ProbeValueText);
        Assert.Equal("100.0 mm", vm.AshSpreadStartChannel.ProbeValueText);
        Assert.Equal("200.0 mm", vm.AshSpreadEndChannel.ProbeValueText);
        Assert.Equal("400.000 mm", vm.AshPressStartChannel.ProbeValueText);
        Assert.Equal("450.000 mm", vm.AshPressEndChannel.ProbeValueText);
        Assert.Equal("2 次", vm.AshSpreadCountChannel.ProbeValueText);
        Assert.Equal("3 次", vm.AshPressCountChannel.ProbeValueText);
        Assert.Equal("1（推力）", vm.ForceDirectionChannel.ProbeValueText);
        Assert.Contains("距离=20.00 mm", vm.SettingsProbeMessage);

        vm.LatestDistance = 123.45;
        vm.LatestStartPosition = 20;
        vm.LatestEndPosition = 440;
        Assert.Equal("123.45", vm.LatestDistanceText);
        Assert.Equal("20.00", vm.LatestStartPositionText);
        Assert.Equal("440.00", vm.LatestEndPositionText);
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

    /// <summary>包装真实仓储，仅在首次读取指定记录时暂停在旧快照上，用于验证过期采样加载被丢弃。</summary>
    private sealed class GatedSampleRepository(ITestDataRepository inner) : ITestDataRepository
    {
        private int _gatedSessionCallCount;

        public int? GateSessionId { get; set; }
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource GateEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task EnsureInitializedAsync(CancellationToken cancellationToken = default) =>
            inner.EnsureInitializedAsync(cancellationToken);

        public Task<AcquisitionSettings> GetOrCreateSettingsAsync(CancellationToken cancellationToken = default) =>
            inner.GetOrCreateSettingsAsync(cancellationToken);

        public Task SaveSettingsAsync(AcquisitionSettings settings, CancellationToken cancellationToken = default) =>
            inner.SaveSettingsAsync(settings, cancellationToken);

        public Task<TestSessionSummary> CreateSessionAsync(
            DateTime startTime, AcquisitionSettings settings, int targetCycleCount = 1,
            float dustWeight = 0, float binEmptyWeight = 0, float binAfterWeight = 0,
            ProgramInfoPositions? programInfo = null,
            CancellationToken cancellationToken = default) =>
            inner.CreateSessionAsync(startTime, settings, targetCycleCount, dustWeight,
                binEmptyWeight, binAfterWeight, programInfo, cancellationToken);

        public Task UpdateSessionWeightsAsync(
            int sessionId, float dustWeight, float binEmptyWeight, float binAfterWeight,
            CancellationToken cancellationToken = default) =>
            inner.UpdateSessionWeightsAsync(sessionId, dustWeight, binEmptyWeight, binAfterWeight, cancellationToken);

        public Task CompleteSessionAsync(
            int sessionId, DateTime endTime, int sampleCount, int completedCycleCount = 1,
            int targetCycleCount = 1, CancellationToken cancellationToken = default) =>
            inner.CompleteSessionAsync(sessionId, endTime, sampleCount, completedCycleCount,
                targetCycleCount, cancellationToken);

        public Task ReopenSessionAsync(int sessionId, int targetCycleCount, CancellationToken cancellationToken = default) =>
            inner.ReopenSessionAsync(sessionId, targetCycleCount, cancellationToken);

        public Task AddMeasurementBatchAsync(
            int sessionId, IReadOnlyList<MeasurementSample> samples, CancellationToken cancellationToken = default) =>
            inner.AddMeasurementBatchAsync(sessionId, samples, cancellationToken);

        public Task<IReadOnlyList<TestSessionSummary>> GetRecentSessionsAsync(
            int maxCount = 50, CancellationToken cancellationToken = default) =>
            inner.GetRecentSessionsAsync(maxCount, cancellationToken);

        public async Task<(TestSessionSummary? Session, IReadOnlyList<MeasurementSample> Samples)> GetSessionSamplesAsync(
            int sessionId, CancellationToken cancellationToken = default)
        {
            var result = await inner.GetSessionSamplesAsync(sessionId, cancellationToken);
            if (sessionId == GateSessionId && Gate is not null && Interlocked.Increment(ref _gatedSessionCallCount) == 1)
            {
                GateEntered.TrySetResult();
                await Gate.Task;
            }

            return result;
        }

        public Task DeleteSessionAsync(int sessionId, CancellationToken cancellationToken = default) =>
            inner.DeleteSessionAsync(sessionId, cancellationToken);

        public Task AddReportExportAsync(ReportExportRecord record, CancellationToken cancellationToken = default) =>
            inner.AddReportExportAsync(record, cancellationToken);
    }

    private sealed class FakeDialogService : IDialogService
    {
        public string? SavePathToReturn { get; set; }
        public string? OpenPathToReturn { get; set; }
        public string? FolderPathToReturn { get; set; }
        public string? LastFolderBrowserInitialDirectory { get; private set; }
        public string? OpenedFilePath { get; set; }
        public object? SettingsDataContext { get; private set; }
        public bool PasswordResult { get; set; } = true;
        public List<(string Title, string Message, string ExpectedPassword)> PasswordPrompts { get; } = new();
        public int HistoryDataOpenCount { get; private set; }
        public bool ConfirmResult { get; set; } = true;
        public List<string> ConfirmTitles { get; } = new();
        public void ShowSettings(object dataContext) => SettingsDataContext = dataContext;
        public bool PromptPassword(string title, string message, string expectedPassword)
        {
            PasswordPrompts.Add((title, message, expectedPassword));
            return PasswordResult;
        }
        public void ShowHistoryData() => HistoryDataOpenCount++;
        public string? ShowSaveFileDialog(string title, string filter, string defaultFileName) => SavePathToReturn;
        public string? ShowOpenFileDialog(string title, string filter) => OpenPathToReturn;
        public string? ShowFolderBrowserDialog(string title, string? initialDirectory = null)
        {
            LastFolderBrowserInitialDirectory = initialDirectory;
            return FolderPathToReturn;
        }
        public void OpenFile(string filePath) => OpenedFilePath = filePath;
        public void ShowInfo(string title, string message) => Infos.Add((title, message));
        public List<(string Title, string Message)> Infos { get; } = new();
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
