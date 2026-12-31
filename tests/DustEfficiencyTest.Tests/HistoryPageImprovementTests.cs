using System.IO;
using ClosedXML.Excel;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using DustEfficiencyTest.Wpf.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace DustEfficiencyTest.Tests;

public class HistoryPageImprovementTests
{
    [Fact]
    public void HistoryAnalysisService_ComputesModeStatsStandardEvaluationsAndOutliers()
    {
        var sessions = new[]
        {
            CreateSummary(1, "C1", TestMode.Carpet, 96),
            CreateSummary(2, "C2", TestMode.Carpet, 97),
            CreateSummary(3, "C3", TestMode.Carpet, 95),
            CreateSummary(4, "H1", TestMode.HardFloor, 88)
        };

        var analysis = HistoryAnalysisService.Analyze(sessions, 94);

        Assert.Equal(2, analysis.ModeStatistics.Count);
        Assert.Equal("地毯模式", analysis.ModeStatistics[0].ModeText);
        Assert.Equal(96, analysis.ModeStatistics[0].AverageAbilityPercent, 3);
        Assert.Equal(96, analysis.ModeStatistics[0].MedianAbilityPercent, 3);
        Assert.Equal(2, analysis.ModeStatistics[0].SpreadPercent, 3);
        Assert.Equal(2, analysis.StandardEvaluations.Count);
        Assert.True(analysis.StandardEvaluations[0].IsComplete);
        Assert.Contains("KT(3)", analysis.StandardEvaluations[0].SummaryText);
        Assert.Equal(1, analysis.OutlierCount);
        Assert.True(HistoryAnalysisService.IsOutlier(88, 94));
        Assert.False(HistoryAnalysisService.IsOutlier(96, 94));
    }

    [Fact]
    public async Task HistorySummaryExportService_WritesFilteredSessionsAndAnalysisSheets()
    {
        var filePath = Path.Combine(Path.GetTempPath(), $"dust_history_summary_{Guid.NewGuid():N}.xlsx");
        try
        {
            var sessions = new[]
            {
                CreateSummary(1, "记录A", TestMode.Carpet, 96),
                CreateSummary(2, "记录B", TestMode.HardFloor, 88)
            };
            var analysis = HistoryAnalysisService.Analyze(sessions, 92);
            await new HistorySummaryExportService().ExportAsync(filePath, sessions, analysis, "最近 7 天");

            using var workbook = new XLWorkbook(filePath);
            Assert.Equal(2, workbook.Worksheets.Count);
            var summary = workbook.Worksheet("筛选汇总");
            Assert.Equal("记录A", summary.Cell(6, 2).GetString());
            Assert.Equal("记录B", summary.Cell(7, 2).GetString());
            Assert.Equal("偏离均值", summary.Cell(7, 12).GetString());

            var analysisSheet = workbook.Worksheet("统计与标准评定");
            Assert.Contains("模式统计与标准评定", analysisSheet.Cell(1, 1).GetString());
            Assert.Contains("GB/T 38048.2-2021", analysisSheet.Cell(10, 2).GetString());
        }
        finally
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
    }

    [Fact]
    public async Task HistoryViewModel_ImprovedFiltersAndSamplePaging_WorkTogether()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"dust_history_improved_{Guid.NewGuid():N}.db");
        var repo = new TestDataRepository(new TestDbContextFactory(dbPath));
        await repo.EnsureInitializedAsync();
        var settings = await repo.GetOrCreateSettingsAsync();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var main = new MainViewModel(
            new DataAcquisitionService(_ => new SimulatedPlcClient()), repo, new DataExportService(), dialog, dispatcher);
        await main.InitializeAsync();

        using var vm = new HistoryViewModel(repo, main, dialog, dispatcher);
        await vm.InitializeAsync();

        var normal = await CreateSessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), TestMode.Carpet, 406, "192.168.1.10");
        await CreateSessionAsync(repo, settings, new DateTime(2026, 12, 20, 10, 0, 0), TestMode.Carpet, 406, "192.168.1.30");
        await CreateSessionAsync(repo, settings, new DateTime(2026, 12, 20, 11, 0, 0), TestMode.Carpet, 406, "192.168.1.30");
        var outlier = await CreateSessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), TestMode.Carpet, 405, "192.168.1.20");

        await repo.AddMeasurementBatchAsync(normal.Id, Enumerable.Range(0, 600)
            .Select(i => new MeasurementSample(
                i, normal.StartTime.AddMilliseconds(i * 100), i * 100, i < 300 ? 1 : 2,
                i % 2 == 0 ? 100 : 0, 10f, 20f, 1f, 20f,
                CycleNumber: i < 300 ? 1 : 2, StartPosition: 20, EndPosition: 440))
            .ToList());

        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.VisibleSessions.Count);
        Assert.Equal(1, vm.OutlierCount);
        Assert.Contains("全部记录", vm.FilterSummaryText);
        Assert.Single(vm.ModeStatistics);
        Assert.Single(vm.StandardEvaluations);
        Assert.Empty(vm.TrendPlotModel!.Annotations);
        vm.SelectSessionById(normal.Id);
        Assert.Single(vm.TrendPlotModel.Annotations);

        vm.OnlyOutliers = true;
        Assert.Single(vm.VisibleSessions);
        Assert.Equal(outlier.Id, vm.VisibleSessions[0].Id);
        Assert.Contains("仅异常", vm.FilterSummaryText);
        vm.SelectSessionById(outlier.Id);
        Assert.True(vm.SelectedSessionIsOutlier);
        Assert.False(vm.IsCurrentSessionLoadedInMain);

        vm.OnlyOutliers = false;
        vm.PlcSearchText = "192.168.1.10";
        Assert.Single(vm.VisibleSessions);
        Assert.Equal(normal.Id, vm.VisibleSessions[0].Id);
        vm.PlcSearchText = string.Empty;

        vm.SelectedSession = vm.VisibleSessions.First(item => item.Id == normal.Id);
        Assert.Equal(100, vm.SelectedSamples.Count);
        Assert.Equal(2, vm.AvailableSampleCycles.Count);
        Assert.Equal("全部次数", vm.SelectedCycleFilterOption?.DisplayText);

        vm.SamplePageSize = 200;
        Assert.Equal(3, vm.SamplePageCount);
        Assert.Equal(3, vm.SamplePageNumber);
        Assert.Equal(200, vm.SelectedSamples.Count);
        vm.SamplePageInputText = "2";
        vm.GoToSamplePageCommand.Execute(null);
        Assert.Equal(2, vm.SamplePageNumber);
        Assert.Equal(200, vm.SelectedSamples.Count);

        vm.SelectedCycleFilterOption = vm.CycleFilterOptions.First(option => option.CycleNumber == 2);
        Assert.Equal(2, vm.SelectedSampleCycle);
        Assert.Equal("第 2 次", vm.SelectedCycleFilterOption.DisplayText);
        Assert.Equal(100, vm.SelectedSamples.Count);
        Assert.Contains("共 600 个采样点", vm.SampleCountText);
        Assert.All(vm.SelectedSamples, sample => Assert.Equal(2, sample.CycleNumber));

        vm.OnlyInRangeSamples = true;
        Assert.Equal(150, vm.SelectedSamples.Count);
        Assert.All(vm.SelectedSamples, sample => Assert.True(sample.IsInPositionRange));

        vm.ResetFiltersCommand.Execute(null);
        Assert.False(vm.OnlyOutliers);
        Assert.Null(vm.SelectedSampleCycle);
        Assert.Equal(500, vm.SamplePageSize);
        Assert.Equal(4, vm.VisibleSessions.Count);
    }

    [Fact]
    public async Task HistoryViewModel_SummaryAndBatchExport_ReportProgressAndCancel()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"dust_history_export_{Guid.NewGuid():N}.db");
        var repo = new TestDataRepository(new TestDbContextFactory(dbPath));
        await repo.EnsureInitializedAsync();
        var settings = await repo.GetOrCreateSettingsAsync();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();

        await using var main = new MainViewModel(
            new DataAcquisitionService(_ => new SimulatedPlcClient()), repo, new DataExportService(), dialog, dispatcher);
        await main.InitializeAsync();

        using var vm = new HistoryViewModel(repo, main, dialog, dispatcher);
        await vm.InitializeAsync();
        await CreateSessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), TestMode.Carpet, 406);
        await CreateSessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), TestMode.Carpet, 408);
        await vm.RefreshCommand.ExecuteAsync(null);

        var summaryPath = Path.Combine(Path.GetTempPath(), $"dust_history_vm_summary_{Guid.NewGuid():N}.xlsx");
        dialog.SavePathToReturn = summaryPath;
        try
        {
            await vm.ExportFilteredSummaryCommand.ExecuteAsync(null);
            Assert.True(File.Exists(summaryPath));
            Assert.Contains("已导出 2 条筛选汇总", vm.StatusMessage);

            dialog.SavePathToReturn = null;
            vm.SyncSelectedSessions(vm.VisibleSessions.ToList());
            Assert.True(vm.BatchExportSelectedExcelCommand.CanExecute(null));
            Assert.True(vm.BatchExportSelectedPdfCommand.CanExecute(null));
            await vm.BatchExportSelectedExcelCommand.ExecuteAsync(null);
            Assert.Contains("批量导出完成", vm.StatusMessage);
            Assert.Contains("成功 0/2", vm.StatusMessage);
        }
        finally
        {
            if (File.Exists(summaryPath))
            {
                File.Delete(summaryPath);
            }
        }
    }

    private static TestSessionSummary CreateSummary(int id, string name, TestMode mode, double ability) =>
        new(id, name, new DateTime(2026, 12, 20, 9, 0, 0).AddDays(id), null, 20,
            "192.168.1.10", 502, "D3000", "D3002", "D3004", "D3006", "D3008", "D3010",
            100, TestMode: mode, DustWeight: 10, BinEmptyWeight: 400,
            BinAfterWeight: (float)(400 + ability / 10.0));

    private static async Task<TestSessionSummary> CreateSessionAsync(
        TestDataRepository repo,
        AcquisitionSettings settings,
        DateTime startTime,
        TestMode mode,
        float binAfterWeight,
        string plcIp = "192.168.1.10")
    {
        var cloned = settings.Clone();
        cloned.TestMode = mode;
        cloned.IpAddress = plcIp;
        var session = await repo.CreateSessionAsync(startTime, cloned, 3, 10, 400, binAfterWeight);
        await repo.CompleteSessionAsync(session.Id, startTime.AddMinutes(6), 0, 3, 3);
        return session;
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
        public void ShowSettings(object dataContext) { }
        public bool PromptPassword(string title, string message, string expectedPassword) => true;
        public void ShowHistoryData() { }
        public string? ShowSaveFileDialog(string title, string filter, string defaultFileName) => SavePathToReturn;
        public string? ShowOpenFileDialog(string title, string filter) => null;
        public string? ShowFolderBrowserDialog(string title, string? initialDirectory = null) => null;
        public void OpenFile(string filePath) { }
        public void ShowInfo(string title, string message) { }
        public void ShowError(string title, string message) { }
        public bool Confirm(string title, string message) => true;
    }

    private sealed class TestDbContextFactory(string dbPath) : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options =
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;

        public AppDbContext CreateDbContext() => new(_options);
    }
}
