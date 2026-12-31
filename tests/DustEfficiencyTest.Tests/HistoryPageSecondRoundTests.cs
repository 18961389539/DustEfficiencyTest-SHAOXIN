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
using OxyPlot.Series;

namespace DustEfficiencyTest.Tests;

public class HistoryPageSecondRoundTests
{
    [Fact]
    public void HistoryAnalysisService_ComputesDailyStatisticsAndAbilityDistribution()
    {
        var sessions = new[]
        {
            CreateSummary(1, new DateTime(2026, 12, 20, 9, 0, 0), 96),
            CreateSummary(2, new DateTime(2026, 12, 20, 10, 0, 0), 98),
            CreateSummary(3, new DateTime(2026, 12, 21, 9, 0, 0), 88)
        };

        var daily = HistoryAnalysisService.GetDailyStatistics(sessions, 94);
        Assert.Equal(2, daily.Count);
        Assert.Equal(new DateTime(2026, 12, 20), daily[0].Date);
        Assert.Equal(2, daily[0].Count);
        Assert.Equal(97, daily[0].AverageAbilityPercent, 3);
        Assert.Equal(96, daily[0].MinAbilityPercent, 3);
        Assert.Equal(98, daily[0].MaxAbilityPercent, 3);
        Assert.Equal(1, daily[0].OutlierCount);
        Assert.Equal(1, daily[1].OutlierCount);

        var buckets = HistoryAnalysisService.GetAbilityDistribution(sessions);
        Assert.NotEmpty(buckets);
        Assert.Equal(sessions.Length, buckets.Sum(bucket => bucket.Count));
        Assert.Equal(100, buckets.Sum(bucket => bucket.Percentage), 3);
        Assert.All(buckets, bucket => Assert.False(string.IsNullOrEmpty(bucket.RangeText)));
    }

    [Fact]
    public void HistoryAnalysisService_AnalyzeSampleQuality_ReportsValidRatioAndRanges()
    {
        var start = new DateTime(2026, 12, 20, 9, 0, 0);
        var samples = new[]
        {
            new MeasurementSample(0, start, 0, 1, 100, 10f, 20f, 1f, 18f, StartPosition: 20, EndPosition: 440),
            new MeasurementSample(1, start.AddMilliseconds(100), 100, 1, 500, 11f, 21f, 2f, 22f, StartPosition: 20, EndPosition: 440),
            new MeasurementSample(2, start.AddMilliseconds(200), 200, 1, 200, 12f, 22f, 3f, 26f, StartPosition: 20, EndPosition: 440)
        };

        var quality = HistoryAnalysisService.AnalyzeSampleQuality(samples, 100);

        Assert.Equal(3, quality.TotalCount);
        Assert.Equal(2, quality.ValidCount);
        Assert.Equal(1, quality.InvalidCount);
        Assert.Equal(200.0 / 3, quality.ValidRatePercent, 3);
        Assert.Equal(100, quality.AverageIntervalMs, 3);
        Assert.Equal(18, quality.PowerMin, 3);
        Assert.Equal(26, quality.PowerMax, 3);
        Assert.Equal(10, quality.PressureMin, 3);
        Assert.Equal(12, quality.PressureMax, 3);
    }

    [Fact]
    public async Task HistorySummaryExportService_WritesLoadedMarkerAndDailyStatistics()
    {
        var filePath = Path.Combine(Path.GetTempPath(), $"dust_history_round2_{Guid.NewGuid():N}.xlsx");
        try
        {
            var sessions = new[]
            {
                CreateSummary(1, new DateTime(2026, 12, 20, 9, 0, 0), 96),
                CreateSummary(2, new DateTime(2026, 12, 21, 9, 0, 0), 88)
            };
            var analysis = HistoryAnalysisService.Analyze(sessions, 92);
            var daily = HistoryAnalysisService.GetDailyStatistics(sessions, 92);

            await new HistorySummaryExportService().ExportAsync(
                filePath, sessions, analysis, "全部记录",
                loadedSessionId: 2, dailyStatistics: daily);

            using var workbook = new XLWorkbook(filePath);
            var summary = workbook.Worksheet("筛选汇总");
            Assert.Equal("", summary.Cell(6, 14).GetString());
            Assert.Equal("是", summary.Cell(7, 14).GetString());

            var analysisSheet = workbook.Worksheet("统计与标准评定");
            var dailyRow = Enumerable.Range(1, 40)
                .First(row => analysisSheet.Cell(row, 1).GetString() == "按测试日期统计");
            Assert.Equal("2026-12-20", analysisSheet.Cell(dailyRow + 2, 1).GetString());
            Assert.Equal("2026-12-21", analysisSheet.Cell(dailyRow + 3, 1).GetString());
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
    public async Task HistoryViewModel_SampleChartQualityAndLocateCommand_WorkTogether()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"dust_history_round2_{Guid.NewGuid():N}.db");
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

        var first = await CreateSessionAsync(repo, settings, new DateTime(2026, 12, 20, 9, 0, 0), 406);
        var second = await CreateSessionAsync(repo, settings, new DateTime(2026, 12, 21, 9, 0, 0), 405, "192.168.1.20");

        var start = first.StartTime;
        await repo.AddMeasurementBatchAsync(first.Id, Enumerable.Range(0, 600)
            .Select(i => new MeasurementSample(
                i, start.AddMilliseconds(i * 100), i * 100, 1,
                i % 3 == 0 ? 500 : 100, 10f + i % 4, 20f, 1f, 18f + i % 5,
                CycleNumber: i < 300 ? 1 : 2, StartPosition: 20, EndPosition: 440,
                ScaleWeight: 100 + i * 0.1f))
            .ToList());

        Assert.True(await main.LoadHistorySessionByIdAsync(first.Id));
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.DailyStatistics.Count);
        Assert.NotEmpty(vm.AbilityDistribution);
        Assert.Contains("覆盖 2 个测试日期", vm.DailyStatisticsSummaryText);
        Assert.Contains("高频区间", vm.AbilityDistributionSummaryText);
        Assert.True(vm.LocateLoadedSessionCommand.CanExecute(null));
        Assert.Null(vm.SelectedSession);

        var navigated = 0;
        vm.SessionNavigateRequested += (_, id) => navigated = id;
        vm.LocateLoadedSessionCommand.Execute(null);
        Assert.Equal(first.Id, vm.SelectedSession?.Id);
        Assert.Equal(first.Id, navigated);
        Assert.Contains("已定位到当前主界面曲线", vm.StatusMessage);

        Assert.NotNull(vm.SampleChartModel);
        var line = Assert.IsType<LineSeries>(vm.SampleChartModel.Series[0]);
        Assert.Equal(600, line.Points.Count);
        Assert.Equal(2, vm.SampleChartModel.Series.Count);
        Assert.Equal(200, Assert.IsType<ScatterSeries>(vm.SampleChartModel.Series[1]).Points.Count);
        Assert.Equal(100, line.Points[0].Y, 3);
        Assert.Equal(600, vm.SampleQuality.TotalCount);
        Assert.Equal(400, vm.SampleQuality.ValidCount);
        Assert.Equal(200, vm.SampleQuality.InvalidCount);
        Assert.Contains("有效点 400/600", vm.SampleQualityText);

        vm.SelectedSampleCycle = 2;
        line = Assert.IsType<LineSeries>(vm.SampleChartModel.Series[0]);
        Assert.Equal(300, line.Points.Count);
        Assert.Equal(100, Assert.IsType<ScatterSeries>(vm.SampleChartModel.Series[1]).Points.Count);

        vm.SelectedCycleFilterOption = vm.CycleFilterOptions[0];
        vm.SelectedSampleMetric = "功率";
        line = Assert.IsType<LineSeries>(vm.SampleChartModel.Series[0]);
        Assert.Equal(18, line.Points[0].Y, 3);
        Assert.Equal("功率", vm.SampleChartMetricUnit);

        // 筛选排除已加载主曲线的记录后，定位命令不可执行
        vm.PlcSearchText = "192.168.1.20";
        Assert.Single(vm.VisibleSessions);
        Assert.Equal(second.Id, vm.VisibleSessions[0].Id);
        Assert.False(vm.LocateLoadedSessionCommand.CanExecute(null));

        // 汇总导出中标记已加载主曲线的记录，并包含日期统计区块
        vm.ResetFiltersCommand.Execute(null);
        var summaryPath = Path.Combine(Path.GetTempPath(), $"dust_history_round2_summary_{Guid.NewGuid():N}.xlsx");
        dialog.SavePathToReturn = summaryPath;
        try
        {
            await vm.ExportFilteredSummaryCommand.ExecuteAsync(null);
            using var workbook = new XLWorkbook(summaryPath);
            Assert.Equal("", workbook.Worksheet("筛选汇总").Cell(6, 14).GetString());
            Assert.Equal("是", workbook.Worksheet("筛选汇总").Cell(7, 14).GetString());
        }
        finally
        {
            if (File.Exists(summaryPath))
            {
                File.Delete(summaryPath);
            }
        }
    }

    private static TestSessionSummary CreateSummary(int id, DateTime startTime, double ability) =>
        new(id, $"S{id}", startTime, startTime.AddMinutes(5), 100,
            "192.168.1.10", 502, "D3000", "D3002", "D3004", "D3006", "D3008", "D3010",
            100, DustWeight: 10, BinEmptyWeight: 400,
            BinAfterWeight: (float)(400 + ability / 10.0));

    private static async Task<TestSessionSummary> CreateSessionAsync(
        TestDataRepository repo,
        AcquisitionSettings settings,
        DateTime startTime,
        float binAfterWeight,
        string plcIp = "192.168.1.10")
    {
        var cloned = settings.Clone();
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
