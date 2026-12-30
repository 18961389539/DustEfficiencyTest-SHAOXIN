using System.IO;
using System.IO.Compression;
using ClosedXML.Excel;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Core.Storage;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Repositories;
using Microsoft.EntityFrameworkCore;

namespace DustEfficiencyTest.Tests;

public sealed class EfCoreRepositoryAndExportTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public EfCoreRepositoryAndExportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"DustEffTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
    }

    [Fact]
    public async Task Repository_PersistsConfigAndSessionsWithPoints()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);

        await repo.EnsureInitializedAsync();

        var defaultSettings = await repo.GetOrCreateSettingsAsync();
        Assert.Equal("192.168.6.6", defaultSettings.IpAddress);
        Assert.Equal(502, defaultSettings.Port);
        Assert.Equal(AcquisitionLimits.PositionSpikeThresholdMmDefault, defaultSettings.PositionSpikeThresholdMm);
        Assert.Equal("D3000", defaultSettings.CycleCountAddress);
        Assert.Equal(PlcDataType.UInt32, defaultSettings.CycleCountDataType);
        Assert.Equal("D3002", defaultSettings.TriggerAddress);
        Assert.Equal(PlcDataType.Int32, defaultSettings.TriggerDataType);
        Assert.Equal("D3004", defaultSettings.DistanceAddress);
        Assert.Equal("D3006", defaultSettings.PressureAddress);
        Assert.Equal("D3008", defaultSettings.VoltageAddress);
        Assert.Equal("D3010", defaultSettings.CurrentAddress);
        Assert.Equal("D3012", defaultSettings.PowerAddress);
        Assert.Equal("D3016", defaultSettings.StartPositionAddress);
        Assert.Equal("D3018", defaultSettings.EndPositionAddress);
        Assert.Equal("D3034", defaultSettings.ForceDirectionAddress);
        Assert.Equal(PlcDataType.Int32, defaultSettings.ForceDirectionDataType);
        Assert.Equal(TestMode.Carpet, defaultSettings.TestMode);
        Assert.Equal(280f, defaultSettings.BrushWidthMillimeters);
        Assert.Equal(1f, defaultSettings.CreviceLengthMeters);
        Assert.Equal("COM2", defaultSettings.ScalePortName);
        Assert.Equal(9600, defaultSettings.ScaleBaudRate);
        Assert.Equal(500, defaultSettings.ScaleCaptureMilliseconds);
        Assert.Equal(ReportOutputDefaults.DefaultDirectory, defaultSettings.ReportOutputDirectory);
        Assert.Equal(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            defaultSettings.ReportOutputDirectory);
        Assert.True(defaultSettings.OpenReportAfterExport);

        defaultSettings.DistanceAddress = "D3020";
        defaultSettings.ForceDirectionAddress = "D3040";
        defaultSettings.ForceDirectionDataType = PlcDataType.UInt16;
        defaultSettings.PositionSpikeThresholdMm = 185;
        defaultSettings.TestMode = TestMode.FloorCrevice;
        defaultSettings.BrushWidthMillimeters = 300f;
        defaultSettings.CreviceLengthMeters = 2f;
        defaultSettings.ScalePortName = "COM8";
        defaultSettings.ReportOutputDirectory = "CustomReports";
        await repo.SaveSettingsAsync(defaultSettings);

        var reloaded = await repo.GetOrCreateSettingsAsync();
        Assert.Equal("D3020", reloaded.DistanceAddress);
        Assert.Equal("D3040", reloaded.ForceDirectionAddress);
        Assert.Equal(PlcDataType.UInt16, reloaded.ForceDirectionDataType);
        Assert.Equal(185, reloaded.PositionSpikeThresholdMm);
        Assert.Equal(TestMode.FloorCrevice, reloaded.TestMode);
        Assert.Equal(300f, reloaded.BrushWidthMillimeters);
        Assert.Equal("COM8", reloaded.ScalePortName);
        Assert.Equal("CustomReports", reloaded.ReportOutputDirectory);

        var session = await repo.CreateSessionAsync(DateTime.Now, reloaded, targetCycleCount: 2);
        var batch = new List<MeasurementSample>
        {
            new(1, DateTime.Now, 0, 1, 100, 120.5f, 220.1f, 8.2f, 1.80f, CycleNumber: 1, CycleElapsedMs: 0, ScaleWeight: 12.3f, StartPosition: 50, EndPosition: 500, ForceDirection: ForceDirection.Push),
            new(2, DateTime.Now.AddMilliseconds(200), 200, 1, 150, 132.4f, 221.3f, 8.6f, 1.90f, CycleNumber: 2, CycleElapsedMs: 0, ScaleWeight: 13.8f, StartPosition: 50, EndPosition: 500, ForceDirection: ForceDirection.Pull)
        };
        await repo.AddMeasurementBatchAsync(session.Id, batch);
        await repo.CompleteSessionAsync(
            session.Id,
            DateTime.Now.AddMilliseconds(400),
            batch.Count,
            completedCycleCount: 2,
            targetCycleCount: 2);

        var (loadedSession, loadedSamples) = await repo.GetSessionSamplesAsync(session.Id);
        Assert.NotNull(loadedSession);
        Assert.Equal(2, loadedSamples.Count);
        Assert.Equal(100, loadedSamples[0].Distance);
        Assert.Equal(132.4f, loadedSamples[1].Pressure, precision: 2);
        Assert.Equal(12.3f, loadedSamples[0].ScaleWeight, precision: 2);
        Assert.Equal(50, loadedSamples[0].StartPosition);
        Assert.Equal(500, loadedSamples[0].EndPosition);
        Assert.Equal(ForceDirection.Push, loadedSamples[0].ForceDirection);
        Assert.Equal(ForceDirection.Pull, loadedSamples[1].ForceDirection);
        Assert.Equal("推力", loadedSamples[0].ForceDirectionText);
        Assert.Equal("拉力", loadedSamples[1].ForceDirectionText);
        Assert.Equal(2, loadedSession!.TargetCycleCount);
        Assert.Equal(2, loadedSession.CompletedCycleCount);
        Assert.Equal(TestMode.FloorCrevice, loadedSession.TestMode);
        Assert.Equal(300f, loadedSession.BrushWidthMillimeters);
        Assert.Equal(2f, loadedSession.CreviceLengthMeters);
        Assert.Equal(new[] { 1, 2 }, loadedSamples.Select(x => x.CycleNumber).ToArray());

        await repo.DeleteSessionAsync(session.Id);
        var recent = await repo.GetRecentSessionsAsync();
        Assert.Empty(recent);
    }

    [Fact]
    public async Task Repository_CreatesReportExportsTable_AndStoresExportRecord()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        await repo.EnsureInitializedAsync();

        var exportedAt = new DateTime(2026, 12, 29, 20, 14, 54);
        await repo.AddReportExportAsync(new ReportExportRecord(
            19, "能效测试_20261229_201330", "C:/Reports/Report_20261229_201454.xlsx", "Excel", exportedAt, "自定义编号"));

        await using var db = factory.CreateDbContext();
        var record = await db.ReportExports.AsNoTracking().SingleAsync();
        Assert.Equal(19, record.TestSessionId);
        Assert.Equal("能效测试_20261229_201330", record.SessionName);
        Assert.Equal("Excel", record.Format);
        Assert.Equal("自定义编号", record.TestNumber);
        Assert.Equal(exportedAt, record.ExportedAt);
    }

    [Fact]
    public void AppFileLog_AndRawSampleTraceRecorder_WriteDiagnosticsToDisk()
    {
        var logDir = Path.Combine(_tempDir, "logs");
        AppFileLog.SetDirectoryForTests(logDir);
        try
        {
            AppFileLog.Warning("ACQ", "轮次丢弃(轮首缺左邻点)");
            var logFile = Directory.GetFiles(logDir, "app-*.log").Single();
            Assert.Contains("轮次丢弃", File.ReadAllText(logFile));

            using var recorder = new RawSampleTraceRecorder();
            var rawPath = recorder.Start("能效测试_20261229_195838", _tempDir);
            recorder.Append(new MeasurementSample(
                1, new DateTime(2026, 12, 29, 19, 58, 39), 100, 1, 591.2, -0.4f, 220f, 8f, 0f,
                CycleNumber: 5, CycleElapsedMs: 100, ForceDirection: ForceDirection.Pull));
            recorder.Stop();

            var lines = File.ReadAllLines(rawPath);
            Assert.Equal(2, lines.Length);
            Assert.Contains("591.20", lines[1]);
            Assert.Contains("CycleNumber", lines[0]);
        }
        finally
        {
            AppFileLog.SetDirectoryForTests(null);
        }
    }

    [Fact]
    public async Task ExportService_WritesValidExcelFile()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 1,
            SessionName: "能效测试_验证",
            StartTime: new DateTime(2026, 12, 8, 11, 0, 0),
            EndTime: new DateTime(2026, 12, 8, 11, 0, 1),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 2,
            CycleCountAddress: "D3000",
            TargetCycleCount: 2,
            CompletedCycleCount: 2,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018");

        var samples = new List<MeasurementSample>
        {
            new(1, new DateTime(2026, 12, 8, 11, 0, 0, 100), 100.0, 1, 50, 110.25f, 220.0f, 8.5f, 1.87f, 1, 100, 11.2f, 20, 400),
            new(2, new DateTime(2026, 12, 8, 11, 0, 0, 200), 200.0, 1, 100, 130.75f, 222.0f, 9.0f, 2.00f, 2, 50, 12.6f, 20, 400)
        };

        var xlsxPath = Path.Combine(_tempDir, "export.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        Assert.True(File.Exists(xlsxPath));

        using var wb = new XLWorkbook(xlsxPath);

        // 还原旧版报表：中文与英文两张记录表，表名保持模板的「38048.2测试记录 / 38048.2 Test Record」
        Assert.Equal(2, wb.Worksheets.Count);
        var reportSheet = wb.Worksheet("38048.2测试记录");
        var englishSheet = wb.Worksheet("38048.2 Test Record");
        Assert.Contains("吸尘器吸尘能力测试记录", reportSheet.Cell("B2").GetString());
        Assert.Contains("Vacuum cleaner dust collection performance test record", englishSheet.Cell("B2").GetString());
        Assert.Equal("程序信息：", reportSheet.Cell("B7").GetString());
        Assert.Equal("电参数：", reportSheet.Cell("B10").GetString());
        Assert.Equal("原始数据：", reportSheet.Cell("B12").GetString());

        Assert.Equal("能效测试_验证", reportSheet.Cell("R2").GetString());
        Assert.Equal("—", reportSheet.Cell("R3").GetString());
        Assert.Equal("实验室", reportSheet.Cell("R4").GetString());
        Assert.Equal("GB/T 38048.2-2021", reportSheet.Cell("R5").GetString());
        Assert.Equal("OP001", reportSheet.Cell("R6").GetString());
        Assert.Equal("吸灰器吸灰能力测试", reportSheet.Cell("D8").GetString());
        Assert.Equal(20.0, reportSheet.Cell("L9").GetValue<double>(), precision: 2);
        Assert.Equal(380.0, reportSheet.Cell("P9").GetValue<double>(), precision: 2);
        Assert.Equal(2, reportSheet.Cell("T9").GetValue<int>());
        Assert.Equal("Dust collection performance test", englishSheet.Cell("D8").GetString());

        // Cycle 1 (B..E) and Cycle 2 (F..I) horizontal template rows starting at row 16
        // 导出位置为相对值：PLC 起始位置 20 为基准，50 → 30、100 → 80
        Assert.Equal(100.0, reportSheet.Cell("B16").GetValue<double>(), precision: 1);
        Assert.Equal(30.0, reportSheet.Cell("C16").GetValue<double>(), precision: 2);
        Assert.Equal(1.87, reportSheet.Cell("D16").GetValue<double>(), precision: 2);
        Assert.Equal(110.25, reportSheet.Cell("E16").GetValue<double>(), precision: 2);

        Assert.Equal(100.0, reportSheet.Cell("F16").GetValue<double>(), precision: 1);
        Assert.Equal(80.0, reportSheet.Cell("G16").GetValue<double>(), precision: 2);
        Assert.Equal(2.00, reportSheet.Cell("H16").GetValue<double>(), precision: 2);
        Assert.Equal(130.75, reportSheet.Cell("I16").GetValue<double>(), precision: 2);

        // 每周期固定 26 行：时间列固定按 100ms 节拍 100 → 1300 循环两轮；缺失行必须留空，不再补 0
        for (var k = 0; k < 13; k++)
        {
            var expectedTime = (k + 1) * 100.0;
            Assert.Equal(expectedTime, reportSheet.Cell($"B{16 + k}").GetValue<double>(), precision: 1);
            Assert.Equal(expectedTime, reportSheet.Cell($"B{29 + k}").GetValue<double>(), precision: 1);
        }

        Assert.True(reportSheet.Cell("C17").IsEmpty());
        Assert.True(reportSheet.Cell("D17").IsEmpty());
        Assert.True(reportSheet.Cell("E17").IsEmpty());

        // Row 42 / 43: 拉力均值 / 推力均值只对真实有效点求平均（空行留空不参与平均）
        Assert.Equal("拉力均值", reportSheet.Cell("D42").GetString());
        Assert.Equal("拉力均值", reportSheet.Cell("H42").GetString());
        Assert.Equal("推力均值", reportSheet.Cell("D43").GetString());
        Assert.Contains("AVERAGE(E16:E28)", reportSheet.Cell("E42").FormulaA1);
        Assert.Contains("AVERAGE(E29:E41)", reportSheet.Cell("E43").FormulaA1);
        Assert.Contains("AVERAGE(I16:I28)", reportSheet.Cell("I42").FormulaA1);
        Assert.Equal(110.25, reportSheet.Cell("E42").GetValue<double>(), precision: 2);
        Assert.Equal(130.75, reportSheet.Cell("I42").GetValue<double>(), precision: 2);
        Assert.True(string.IsNullOrEmpty(reportSheet.Cell("E43").GetString()));
        Assert.True(string.IsNullOrEmpty(reportSheet.Cell("I43").GetString()));

        // 电参数标签规范化（Hz、平均输入功率、去掉尾随空格）
        Assert.Equal("工作频率（Hz）", reportSheet.Cell("F11").GetString());
        Assert.Equal("平均输入功率（W）", reportSheet.Cell("N11").GetString());
        Assert.Equal("测试电压（V）", reportSheet.Cell("R11").GetString());

        // 能耗区（第 45~47 行）
        Assert.Equal("能耗：", reportSheet.Cell("B44").GetString());
        Assert.Equal(0.10, reportSheet.Cell("D45").GetValue<double>(), precision: 2);
        Assert.Equal(0.05, reportSheet.Cell("H45").GetValue<double>(), precision: 2);
        Assert.Equal(1.87, reportSheet.Cell("D46").GetValue<double>(), precision: 2);
        Assert.Equal(2.00, reportSheet.Cell("H46").GetValue<double>(), precision: 2);
        Assert.Equal(0.15, reportSheet.Cell("D47").GetValue<double>(), precision: 2);
        Assert.InRange(reportSheet.Cell("H47").GetValue<double>(), 1.90, 2.00);
        Assert.True(reportSheet.Cell("L47").GetValue<double>() > 0);
        Assert.Contains("AVERAGE(E42,I42,M42,Q42,U42)", reportSheet.Cell("P47").FormulaA1);
        // 总推力均值公式必须引用各周期的推力均值列（E43/I43/M43/Q43/U43）
        Assert.Contains("AVERAGE(E43,I43,M43,Q43,U43)", reportSheet.Cell("T47").FormulaA1);
        Assert.Equal((110.25 + 130.75) / 2d, reportSheet.Cell("P47").GetValue<double>(), precision: 2);

        // 称重区（第 48~49 行）：未录入称重时显示「—」，不再用采样点电子秤数值回退，也不给出假的 0.00%
        Assert.Equal("地毯吸尘能力：", reportSheet.Cell("B48").GetString());
        Assert.Equal("地刷宽度（mm）", reportSheet.Cell("B49").GetString());
        Assert.Equal(280.0, reportSheet.Cell("D49").GetValue<double>(), precision: 2);
        Assert.Equal("施加灰尘重量（g）", reportSheet.Cell("F49").GetString());
        Assert.Equal("储尘器初始重量（g）", reportSheet.Cell("J49").GetString());
        Assert.Equal("吸尘后储尘器重量（g）", reportSheet.Cell("N49").GetString());
        Assert.Equal("吸尘率（%）", reportSheet.Cell("R49").GetString());
        Assert.Equal("—", reportSheet.Cell("H49").GetString());
        Assert.Equal("—", reportSheet.Cell("L49").GetString());
        Assert.Equal("—", reportSheet.Cell("P49").GetString());
        Assert.Equal("—", reportSheet.Cell("T49").GetString());

        // Embedded template charts must remain intact（每张记录表各一个图表）
        using var zip = ZipFile.OpenRead(xlsxPath);
        Assert.Contains(zip.Entries, e => e.FullName == "xl/charts/chart1.xml");
        Assert.Contains(zip.Entries, e => e.FullName == "xl/charts/chart2.xml");
    }

    [Fact]
    public async Task ExportService_ExcelWithManyPointsAndSixCycles_PreservesFooterAndWritesDetailSheet()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 2,
            SessionName: "能效测试_6周期",
            StartTime: new DateTime(2026, 12, 8, 14, 0, 0),
            EndTime: new DateTime(2026, 12, 8, 14, 1, 0),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 45,
            CycleCountAddress: "D3000",
            TargetCycleCount: 6,
            CompletedCycleCount: 6,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018");

        var samples = new List<MeasurementSample>();
        long idx = 0;
        // Cycle 1 has 40 points (>26 template row cap) and Cycles 2..6 have 1 point each
        for (var i = 0; i < 40; i++)
        {
            idx++;
            samples.Add(new MeasurementSample(
                idx, DateTime.Now, idx * 100.0, 1,
                20 + i * 10, 120f + i, 220f, 8f, 1500f + i,
                CycleNumber: 1, CycleElapsedMs: (i + 1) * 100.0,
                ScaleWeight: 10f, StartPosition: 10, EndPosition: 700));
        }
        for (var cycle = 2; cycle <= 6; cycle++)
        {
            idx++;
            samples.Add(new MeasurementSample(
                idx, DateTime.Now, idx * 100.0, 1,
                100 * cycle, 140f, 221f, 8.5f, 1600f,
                CycleNumber: cycle, CycleElapsedMs: 200.0,
                ScaleWeight: 12f, StartPosition: 10, EndPosition: 700));
        }

        var xlsxPath = Path.Combine(_tempDir, "export_6cycles.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);

        using var wb = new XLWorkbook(xlsxPath);
        Assert.Equal(2, wb.Worksheets.Count);
        var reportSheet = wb.Worksheet("38048.2测试记录");

        // 旧版报表行 42/43 为拉力/推力均值；周期 1 超过 26 个点时两段各取前 13 个连续采样点，
        // 最后一行（row 41）对应原始第 26 个点（i=25）；位置减去 PLC 起始位置 10（270 → 260、600 → 590）
        Assert.Equal("能耗：", reportSheet.Cell("B44").GetString());
        Assert.Equal("拉力均值", reportSheet.Cell("D42").GetString());
        Assert.Equal(1300.0, reportSheet.Cell("B41").GetValue<double>(), precision: 1);
        Assert.Equal(260.0, reportSheet.Cell("C41").GetValue<double>(), precision: 1);
        Assert.Equal(1525.0, reportSheet.Cell("D41").GetValue<double>(), precision: 2);
        Assert.Equal(145.0, reportSheet.Cell("E41").GetValue<double>(), precision: 2);

        // Cycle 6 written to columns V..Y (time / position / power / resistance)
        Assert.Equal("周期：6", reportSheet.Cell("V13").GetString());
        Assert.Contains("V13:Y13", reportSheet.MergedRanges.Select(r => r.RangeAddress.ToString()));
        Assert.Equal(100.0, reportSheet.Cell("V16").GetValue<double>(), precision: 1);
        Assert.Equal(590.0, reportSheet.Cell("W16").GetValue<double>(), precision: 2);
        Assert.Equal(1600.0, reportSheet.Cell("X16").GetValue<double>(), precision: 2);
        Assert.Equal(140.0, reportSheet.Cell("Y16").GetValue<double>(), precision: 2);
        Assert.Equal("拉力均值", reportSheet.Cell("X42").GetString());
        Assert.Contains("AVERAGE(Y16:Y28)", reportSheet.Cell("Y42").FormulaA1);
        Assert.Equal("推力均值", reportSheet.Cell("X43").GetString());
        Assert.Contains("AVERAGE(Y29:Y41)", reportSheet.Cell("Y43").FormulaA1);
        Assert.Equal(reportSheet.Cell("B16").Style.NumberFormat.Format, reportSheet.Cell("V16").Style.NumberFormat.Format);
        Assert.Equal(reportSheet.Cell("D16").Style.NumberFormat.Format, reportSheet.Cell("X16").Style.NumberFormat.Format);

        // 超过 5 个周期时打印区域与图表系列自动延伸
        Assert.EndsWith("!$B$2:$Y$73", printAreaText(reportSheet), StringComparison.OrdinalIgnoreCase);
        using var zip = ZipFile.OpenRead(xlsxPath);
        var chartEntry = zip.GetEntry("xl/charts/chart1.xml")!;
        using var reader = new StreamReader(chartEntry.Open());
        var chartXml = await reader.ReadToEndAsync();
        Assert.Contains("周期6移动阻力", chartXml);
        Assert.Equal(6, System.Text.RegularExpressions.Regex.Matches(chartXml, "<c:ser>").Count);
        Assert.Contains("$W$16:$W$41", chartXml);
        Assert.Contains("$Y$16:$Y$41", chartXml);
    }

    [Fact]
    public async Task ExportService_UsesSessionThreeStepWeightsInFooter()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 3,
            SessionName: "称重测试_001",
            StartTime: new DateTime(2026, 12, 8, 14, 30, 0),
            EndTime: new DateTime(2026, 12, 8, 14, 30, 5),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 1,
            CycleCountAddress: "D3000",
            TargetCycleCount: 1,
            CompletedCycleCount: 1,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018",
            DustWeight: 1.41f,
            BinEmptyWeight: 407.80f,
            BinAfterWeight: 409.22f);

        var samples = new List<MeasurementSample>
        {
            new(1, DateTime.Now, 100, 1, 100, 120f, 220f, 8f, 1500f, 1, 100, 0f, 20, 400)
        };

        var xlsxPath = Path.Combine(_tempDir, "export_weights.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);

        using var wb = new XLWorkbook(xlsxPath);
        var reportSheet = wb.Worksheet("38048.2测试记录");
        Assert.Equal("地毯吸尘能力：", reportSheet.Cell("B48").GetString());
        Assert.Equal("地刷宽度（mm）", reportSheet.Cell("B49").GetString());
        Assert.Equal(280.0, reportSheet.Cell("D49").GetValue<double>(), precision: 2);
        Assert.Equal("施加灰尘重量（g）", reportSheet.Cell("F49").GetString());
        Assert.Equal("储尘器初始重量（g）", reportSheet.Cell("J49").GetString());
        Assert.Equal("吸尘后储尘器重量（g）", reportSheet.Cell("N49").GetString());
        Assert.Equal("吸尘率（%）", reportSheet.Cell("R49").GetString());
        Assert.Equal(1.41, reportSheet.Cell("H49").GetValue<double>(), precision: 2);
        Assert.Equal(407.80, reportSheet.Cell("L49").GetValue<double>(), precision: 2);
        Assert.Equal(409.22, reportSheet.Cell("P49").GetValue<double>(), precision: 2);
        Assert.Equal(100.71, reportSheet.Cell("T49").GetValue<double>(), precision: 2);
    }

    [Fact]
    public async Task Repository_UpgradesExistingDatabaseWithCycleColumns()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        await repo.EnsureInitializedAsync();

        var settings = await repo.GetOrCreateSettingsAsync();
        var session = await repo.CreateSessionAsync(DateTime.Now, settings);
        await repo.AddMeasurementBatchAsync(
            session.Id,
            new[] { new MeasurementSample(1, DateTime.Now, 0, 1, 10, 1, 2, 3, 4) });
        await repo.CompleteSessionAsync(session.Id, DateTime.Now.AddMilliseconds(100), 1);

        await using (var legacyDb = factory.CreateDbContext())
        {
            await legacyDb.Database.ExecuteSqlRawAsync(
                """UPDATE "PlcConfigs" SET "TriggerAddress" = 'D4', "DistanceAddress" = 'D500', "PressureAddress" = 'D400' """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "CycleCountAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "CycleCountDataType" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ScaleAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ScaleDataType" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "StartPositionAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "StartPositionDataType" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "EndPositionAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "EndPositionDataType" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ForceDirectionAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ForceDirectionDataType" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "AshPressEndAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "AshPressEndDataType" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "AshSpreadCountAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "AshSpreadCountDataType" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "AshPressCountAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "AshPressCountDataType" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "TestMode" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "BrushWidthMillimeters" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "CreviceLengthMeters" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ScalePortName" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ScaleBaudRate" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ScaleCaptureMilliseconds" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ReportOutputDirectory" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "ReportTemplateFileName" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "PlcConfigs" DROP COLUMN "OpenReportAfterExport" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "CycleCountAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "TargetCycleCount" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "CompletedCycleCount" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "ScaleAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "StartPositionAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "EndPositionAddress" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "AshSpreadCount" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "AshPressCount" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "TestMode" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "BrushWidthMillimeters" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "TestSessions" DROP COLUMN "CreviceLengthMeters" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MeasurementPoints" DROP COLUMN "CycleNumber" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MeasurementPoints" DROP COLUMN "CycleElapsedMs" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MeasurementPoints" DROP COLUMN "ScaleWeight" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MeasurementPoints" DROP COLUMN "StartPosition" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MeasurementPoints" DROP COLUMN "EndPosition" """);
            await legacyDb.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MeasurementPoints" DROP COLUMN "ForceDirection" """);
        }

        await repo.EnsureInitializedAsync();

        var upgradedSettings = await repo.GetOrCreateSettingsAsync();
        var (upgradedSession, upgradedSamples) = await repo.GetSessionSamplesAsync(session.Id);
        Assert.Equal("D3000", upgradedSettings.CycleCountAddress);
        Assert.Equal("D3002", upgradedSettings.TriggerAddress);
        Assert.Equal("D3004", upgradedSettings.DistanceAddress);
        Assert.Equal("D3016", upgradedSettings.StartPositionAddress);
        Assert.Equal("D3018", upgradedSettings.EndPositionAddress);
        Assert.Equal("D3034", upgradedSettings.ForceDirectionAddress);
        Assert.Equal(PlcDataType.Int32, upgradedSettings.ForceDirectionDataType);
        Assert.Equal("D250", upgradedSettings.AshSpreadCountAddress);
        Assert.Equal(PlcDataType.UInt32, upgradedSettings.AshSpreadCountDataType);
        Assert.Equal("D500", upgradedSettings.AshPressCountAddress);
        Assert.Equal(PlcDataType.UInt32, upgradedSettings.AshPressCountDataType);
        Assert.Equal(TestMode.Carpet, upgradedSettings.TestMode);
        Assert.Equal(280f, upgradedSettings.BrushWidthMillimeters);
        Assert.Equal("COM2", upgradedSettings.ScalePortName);
        Assert.Equal(ReportOutputDefaults.DefaultDirectory, upgradedSettings.ReportOutputDirectory);
        Assert.Equal(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            upgradedSettings.ReportOutputDirectory);
        Assert.NotNull(upgradedSession);
        Assert.Equal(1, upgradedSession.TargetCycleCount);
        Assert.Equal(1, upgradedSession.CompletedCycleCount);
        Assert.Equal(0, upgradedSession.AshSpreadCount);
        Assert.Equal(0, upgradedSession.AshPressCount);
        Assert.Single(upgradedSamples);
        Assert.Equal(1, upgradedSamples[0].CycleNumber);
        Assert.Equal(0, upgradedSamples[0].CycleElapsedMs);
        Assert.Equal(ForceDirection.Unknown, upgradedSamples[0].ForceDirection);
    }

    [Fact]
    public async Task Repository_ProgramInfoCountAddressesAndSessionCounts_RoundTrip()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        await repo.EnsureInitializedAsync();

        var settings = await repo.GetOrCreateSettingsAsync();
        settings.AshSpreadCountAddress = "D260";
        settings.AshSpreadCountDataType = PlcDataType.Int32;
        settings.AshPressCountAddress = "D510";
        settings.AshPressCountDataType = PlcDataType.Int32;
        settings.ForceDirectionAddress = "D3044";
        settings.ForceDirectionDataType = PlcDataType.Int16;
        await repo.SaveSettingsAsync(settings);

        var saved = await repo.GetOrCreateSettingsAsync();
        Assert.Equal("D260", saved.AshSpreadCountAddress);
        Assert.Equal(PlcDataType.Int32, saved.AshSpreadCountDataType);
        Assert.Equal("D510", saved.AshPressCountAddress);
        Assert.Equal(PlcDataType.Int32, saved.AshPressCountDataType);
        Assert.Equal("D3044", saved.ForceDirectionAddress);
        Assert.Equal(PlcDataType.Int16, saved.ForceDirectionDataType);

        var programInfo = new ProgramInfoPositions(
            AshSpreadStart: 100,
            AshSpreadEnd: 200,
            AshPressStart: 400,
            AshPressEnd: 450,
            AshSpreadCount: 7,
            AshPressCount: 9);
        var session = await repo.CreateSessionAsync(DateTime.Now, saved, 6, programInfo: programInfo);
        var (loaded, _) = await repo.GetSessionSamplesAsync(session.Id);

        Assert.NotNull(loaded);
        Assert.Equal(7, loaded!.AshSpreadCount);
        Assert.Equal(9, loaded.AshPressCount);
    }

    [Fact]
    public async Task ExportService_ExcludesNonPositiveDistanceSamplesFromExcel()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 4,
            SessionName: "有效区间过滤验证",
            StartTime: new DateTime(2026, 12, 24, 10, 0, 0),
            EndTime: new DateTime(2026, 12, 24, 10, 0, 1),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 5,
            CycleCountAddress: "D3000",
            TargetCycleCount: 2,
            CompletedCycleCount: 2,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018");

        var samples = new List<MeasurementSample>
        {
            new(1, new DateTime(2026, 12, 24, 10, 0, 0, 50), 50.0, 1, 0, 999f, 220f, 8f, 9999f, 1, 50, 999f, 20, 400),
            new(2, new DateTime(2026, 12, 24, 10, 0, 0, 75), 75.0, 1, -10, 999f, 220f, 8f, 9999f, 1, 75, 999f, 20, 400),
            new(3, new DateTime(2026, 12, 24, 10, 0, 0, 100), 100.0, 1, 100, 120.25f, 220f, 8.5f, 1500f, 1, 100, 11.2f, 20, 400),
            new(4, new DateTime(2026, 12, 24, 10, 0, 0, 150), 150.0, 1, 0, 999f, 220f, 8f, 9999f, 2, 50, 999f, 20, 400),
            new(5, new DateTime(2026, 12, 24, 10, 0, 0, 200), 200.0, 1, 250, 130.75f, 222f, 9f, 2000f, 2, 200, 12.6f, 20, 400)
        };

        var xlsxPath = Path.Combine(_tempDir, "valid_only.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        using var wb = new XLWorkbook(xlsxPath);

        // 旧版报表只有两张记录表，没有单独的原始数据明细表；距离不大于 0 的无效采样点不再写入
        // 导出位置减去 PLC 起始位置 20：100 → 80、250 → 230
        Assert.Equal(2, wb.Worksheets.Count);
        var reportSheet = wb.Worksheet("38048.2测试记录");
        Assert.Equal(100.0, reportSheet.Cell("B16").GetValue<double>(), precision: 1);
        Assert.Equal(80.0, reportSheet.Cell("C16").GetValue<double>(), precision: 2);
        Assert.Equal(1500.0, reportSheet.Cell("D16").GetValue<double>(), precision: 2);
        Assert.Equal(120.25, reportSheet.Cell("E16").GetValue<double>(), precision: 2);
        Assert.True(reportSheet.Cell("C17").IsEmpty());
        Assert.True(reportSheet.Cell("D17").IsEmpty());
        Assert.True(reportSheet.Cell("E17").IsEmpty());
        Assert.Equal(100.0, reportSheet.Cell("F16").GetValue<double>(), precision: 1);
        Assert.Equal(230.0, reportSheet.Cell("G16").GetValue<double>(), precision: 2);
        Assert.Equal(2000.0, reportSheet.Cell("H16").GetValue<double>(), precision: 2);
        Assert.Equal(130.75, reportSheet.Cell("I16").GetValue<double>(), precision: 2);
        Assert.Equal(0.10, reportSheet.Cell("D45").GetValue<double>(), precision: 2);
        Assert.Equal(0.20, reportSheet.Cell("H45").GetValue<double>(), precision: 2);
        Assert.Equal(0.30, reportSheet.Cell("D47").GetValue<double>(), precision: 2);
        Assert.Equal(1500.0, reportSheet.Cell("D46").GetValue<double>(), precision: 2);
        Assert.Equal(2000.0, reportSheet.Cell("H46").GetValue<double>(), precision: 2);
        Assert.Equal(120.25, reportSheet.Cell("E42").GetValue<double>(), precision: 2);
        Assert.Equal(130.75, reportSheet.Cell("I42").GetValue<double>(), precision: 2);
    }

    [Fact]
    public async Task ExportService_ExcelDetailSheetRepeatsThreeWeighingResults()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 5,
            SessionName: "三次称重明细验证",
            StartTime: new DateTime(2026, 12, 24, 11, 0, 0),
            EndTime: new DateTime(2026, 12, 24, 11, 0, 1),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 2,
            CycleCountAddress: "D3000",
            TargetCycleCount: 1,
            CompletedCycleCount: 1,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018",
            DustWeight: 1.41f,
            BinEmptyWeight: 407.80f,
            BinAfterWeight: 409.22f,
            TestMode: TestMode.HardFloor);

        var samples = new List<MeasurementSample>
        {
            new(1, new DateTime(2026, 12, 24, 11, 0, 0, 100), 100.0, 1, 100, 120f, 220f, 8f, 1500f, 1, 100, 0f, 20, 400),
            new(2, new DateTime(2026, 12, 24, 11, 0, 0, 200), 200.0, 1, 200, 130f, 222f, 9f, 2000f, 1, 200, 0f, 20, 400)
        };

        var xlsxPath = Path.Combine(_tempDir, "weighing_detail.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        using var wb = new XLWorkbook(xlsxPath);
        Assert.Equal(2, wb.Worksheets.Count);
        var reportSheet = wb.Worksheet("38048.2测试记录");
        var englishSheet = wb.Worksheet("38048.2 Test Record");

        // 硬地板模式：旧版报表第 48~49 行的标题与三步称重单元格
        Assert.Equal("硬地板吸灰能力：", reportSheet.Cell("B48").GetString());
        Assert.Equal("地刷宽度（mm）", reportSheet.Cell("B49").GetString());
        Assert.Equal("施加灰尘重量（g）", reportSheet.Cell("F49").GetString());
        Assert.Equal("干布净重（g）", reportSheet.Cell("J49").GetString());
        Assert.Equal("擦拭后干布重（g）", reportSheet.Cell("N49").GetString());
        Assert.Equal("吸灰率（%）", reportSheet.Cell("R49").GetString());
        Assert.Equal(280.0, reportSheet.Cell("D49").GetValue<double>(), precision: 2);
        Assert.Equal(1.41, reportSheet.Cell("H49").GetValue<double>(), precision: 2);
        Assert.Equal(407.80, reportSheet.Cell("L49").GetValue<double>(), precision: 2);
        Assert.Equal(409.22, reportSheet.Cell("P49").GetValue<double>(), precision: 2);
        Assert.Equal(0.00, reportSheet.Cell("T49").GetValue<double>(), precision: 2);

        // 英文表同步写入对应的英文标签与数值
        Assert.Equal("Hard floor dust removal ability：", englishSheet.Cell("B48").GetString());
        Assert.Equal("Apply dust weight（g）", englishSheet.Cell("F49").GetString());
        Assert.Equal("Dry cloth net weight（g）", englishSheet.Cell("J49").GetString());
        Assert.Equal("Cloth weight after wiping（g）", englishSheet.Cell("N49").GetString());
        Assert.Equal("Dust removal rate（%）", englishSheet.Cell("R49").GetString());
        Assert.Equal(1.41, englishSheet.Cell("H49").GetValue<double>(), precision: 2);
        Assert.Equal(407.80, englishSheet.Cell("L49").GetValue<double>(), precision: 2);
        Assert.Equal(409.22, englishSheet.Cell("P49").GetValue<double>(), precision: 2);
        Assert.Equal(0.00, englishSheet.Cell("T49").GetValue<double>(), precision: 2);
    }

    [Fact]
    public async Task Repository_MigratesLegacyReportsDefaultToDesktop_ButKeepsCustomDirectory()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        await repo.EnsureInitializedAsync();

        var settings = await repo.GetOrCreateSettingsAsync();
        // 模拟旧版本保存下来的默认值（相对路径 Reports）
        settings.ReportOutputDirectory = ReportOutputDefaults.LegacyDefaultDirectory;
        await repo.SaveSettingsAsync(settings);

        await repo.EnsureInitializedAsync();
        var migrated = await repo.GetOrCreateSettingsAsync();
        Assert.Equal(ReportOutputDefaults.DefaultDirectory, migrated.ReportOutputDirectory);

        // 用户自定义的目录不被迁移覆盖
        migrated.ReportOutputDirectory = _tempDir;
        await repo.SaveSettingsAsync(migrated);

        await repo.EnsureInitializedAsync();
        var customized = await repo.GetOrCreateSettingsAsync();
        Assert.Equal(_tempDir, customized.ReportOutputDirectory);
    }

    [Fact]
    public async Task ExportService_Pdf_ContainsReportContent()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 6,
            SessionName: "能效测试_PDF",
            StartTime: new DateTime(2026, 12, 24, 19, 0, 0),
            EndTime: new DateTime(2026, 12, 24, 19, 0, 1),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 3,
            CycleCountAddress: "D3000",
            TargetCycleCount: 2,
            CompletedCycleCount: 2,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018",
            DustWeight: 1.41f,
            BinEmptyWeight: 407.80f,
            BinAfterWeight: 409.22f,
            TestMode: TestMode.Carpet,
            BrushWidthMillimeters: 280f,
            CreviceLengthMeters: 1f);

        var samples = new List<MeasurementSample>
        {
            new(1, new DateTime(2026, 12, 24, 19, 0, 0, 100), 100.0, 1, 100, 120.25f, 220.0f, 8.5f, 1.87f, 1, 100, 11.2f, 20, 400),
            new(2, new DateTime(2026, 12, 24, 19, 0, 0, 200), 200.0, 1, 400, 130.75f, 222.0f, 9.0f, 2.00f, 1, 200, 12.6f, 20, 400),
            new(3, new DateTime(2026, 12, 24, 19, 0, 0, 300), 250.0, 1, 250, 999f, 999f, 9.0f, 9.00f, 2, 250, 999f, 20, 400),
            new(4, new DateTime(2026, 12, 24, 19, 0, 0, 400), 50.0, 1, 50, 999f, 999f, 9.0f, 9.00f, 2, 50, 999f, 20, 400)
        };

        var pdfPath = Path.Combine(_tempDir, "export.pdf");
        await exportService.ExportToPdfAsync(pdfPath, session, samples);

        Assert.True(File.Exists(pdfPath));
        var bytes = await File.ReadAllBytesAsync(pdfPath);
        Assert.True(bytes.Length > 1000);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(bytes, 0, 5));

        // 基本完整性检查：包含 PDF 目录与页面对象
        var text = System.Text.Encoding.Latin1.GetString(bytes);
        Assert.Contains("/Type /Catalog", text);
        Assert.Contains("/Type /Page", text);

        // 实际导出走 LegacyPdfReportBuilder：只验证真实生成的 PDF 文件与分页结果
        Assert.True(bytes.Length > 0);

        // 大量采样点：多页生成正常且文件更大
        var manySamples = Enumerable.Range(1, 120)
            .Select(i => new MeasurementSample(
                SampleIndex: i,
                Timestamp: new DateTime(2026, 12, 24, 19, 0, 0).AddMilliseconds(i * 100),
                ElapsedMs: i * 100.0,
                TriggerValue: 1,
                Distance: 21 + (i * 7) % 450,
                Pressure: 100 + i * 0.5f,
                Voltage: 220f + i * 0.1f,
                Current: 8f + i * 0.01f,
                Power: 1.5f + i * 0.01f,
                CycleNumber: i % 6 + 1,
                CycleElapsedMs: i * 100.0,
                ScaleWeight: 10f + i * 0.05f,
                StartPosition: 20,
                EndPosition: 480))
            .ToList();
        var manyPdfPath = Path.Combine(_tempDir, "export_many.pdf");
        await exportService.ExportToPdfAsync(manyPdfPath, session, manySamples);
        Assert.True(new FileInfo(manyPdfPath).Length > 1000);
    }

    [Fact]
    public async Task ExportService_ExcelReport_HasNoTemplateDefects()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 7,
            SessionName: "能效测试_模板缺陷验证",
            StartTime: new DateTime(2026, 12, 24, 19, 0, 0),
            EndTime: new DateTime(2026, 12, 24, 19, 0, 10),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 10,
            CycleCountAddress: "D3000",
            TargetCycleCount: 10,
            CompletedCycleCount: 10,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018",
            TestMode: TestMode.Carpet);

        var samples = new List<MeasurementSample>();
        long index = 0;
        for (var cycle = 1; cycle <= 10; cycle++)
        {
            for (var k = 0; k < 2; k++)
            {
                index++;
                samples.Add(new MeasurementSample(
                    SampleIndex: index,
                    Timestamp: session.StartTime.AddMilliseconds(index * 100),
                    ElapsedMs: index * 100,
                    TriggerValue: 1,
                    Distance: 510 + cycle * 10 + k,
                    Pressure: 3.5f,
                    Voltage: 0f,
                    Current: 0f,
                    Power: 100f + cycle,
                    CycleNumber: cycle,
                    CycleElapsedMs: 200 + k * 200,
                    ScaleWeight: 0f,
                    StartPosition: 500,
                    EndPosition: 800));
            }
        }

        var xlsxPath = Path.Combine(_tempDir, "template_defects.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);

        using var wb = new XLWorkbook(xlsxPath);
        var report = wb.Worksheet("38048.2测试记录");
        var english = wb.Worksheet("38048.2 Test Record");

        // 1) 模板残留的 Sheet1 / Sheet2 已移除；两张记录表名称与旧版报表一致
        Assert.Equal(2, wb.Worksheets.Count);
        Assert.DoesNotContain(wb.Worksheets, ws => ws.Name is "Sheet1" or "Sheet2");
        Assert.Equal("38048.2 Test Record", english.Name);

        // 2) 旧版版式完整保留：合并标题、程序信息/电参数/原始数据区块、单位与数值格式
        Assert.Equal("苏州布拉捷有限公司\n吸尘器吸尘能力测试记录", report.Cell("B2").GetString());
        Assert.Equal("Suzhou BLG Co.,Ltd\nVacuum cleaner dust collection performance test record", english.Cell("B2").GetString());
        Assert.Equal("程序信息：", report.Cell("B7").GetString());
        Assert.Equal("电参数：", report.Cell("B10").GetString());
        Assert.Equal("原始数据：", report.Cell("B12").GetString());
        Assert.Equal("吸灰器吸灰能力测试", report.Cell("D8").GetString());
        Assert.Equal("—", report.Cell("R3").GetString());
        Assert.Contains("B2:N6", report.MergedRanges.Select(r => r.RangeAddress.ToString()));
        Assert.Equal("0.00_ ", report.Cell("D16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("B16").Style.NumberFormat.Format, report.Cell("V16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("C16").Style.NumberFormat.Format, report.Cell("W16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("D16").Style.NumberFormat.Format, report.Cell("X16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("E16").Style.NumberFormat.Format, report.Cell("Y16").Style.NumberFormat.Format);

        // 3) 周期 6~10 的合并区、列宽、样式与周期 1~5 一致
        foreach (var mergeRef in new[] { "V13:Y13", "Z13:AC13", "AD13:AG13", "AH13:AK13", "AL13:AO13" })
        {
            Assert.Contains(mergeRef, report.MergedRanges.Select(r => r.RangeAddress.ToString()));
        }

        Assert.Equal(report.Column(4).Width, report.Column(24).Width, precision: 1);
        Assert.Equal(report.Cell("D16").Style.Border.BottomBorder, report.Cell("X16").Style.Border.BottomBorder);
        Assert.Equal(report.Cell("C16").Style.Border.RightBorder, report.Cell("W16").Style.Border.RightBorder);
        Assert.Equal(report.Cell("D16").Style.Alignment.Horizontal, report.Cell("X16").Style.Alignment.Horizontal);
        Assert.Equal(report.Cell("B16").Style.NumberFormat.Format, report.Cell("AL16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("B16").Style.NumberFormat.Format, report.Cell("V16").Style.NumberFormat.Format);

        // 4) 周期 6~10 的标题、表头与数据写入正确（每周期 4 列：时间/位置/功率/移动阻力）
        // 位置减去 PLC 起始位置 500：570 → 70、571 → 71、610 → 110
        Assert.Equal("周期：6", report.Cell("V13").GetString());
        Assert.Equal("周期：10", report.Cell("AL13").GetString());
        Assert.Equal("时间", report.Cell("V14").GetString());
        Assert.Equal("位置", report.Cell("W14").GetString());
        Assert.Equal("功率", report.Cell("X14").GetString());
        Assert.Equal("移动阻力", report.Cell("Y14").GetString());
        Assert.Equal("ms", report.Cell("V15").GetString());
        Assert.Equal("W", report.Cell("X15").GetString());
        Assert.Equal(100.0, report.Cell("V16").GetValue<double>(), precision: 1);
        Assert.Equal(70.0, report.Cell("W16").GetValue<double>(), precision: 1);
        Assert.Equal(106.0, report.Cell("X16").GetValue<double>(), precision: 2);
        Assert.Equal(3.5, report.Cell("Y16").GetValue<double>(), precision: 2);
        Assert.Equal(200.0, report.Cell("V17").GetValue<double>(), precision: 1);
        Assert.Equal(71.0, report.Cell("W17").GetValue<double>(), precision: 1);
        Assert.Equal(106.0, report.Cell("X17").GetValue<double>(), precision: 2);
        Assert.Equal(300.0, report.Cell("V18").GetValue<double>(), precision: 1);
        Assert.True(report.Cell("X18").IsEmpty());
        Assert.Equal(100.0, report.Cell("AL16").GetValue<double>(), precision: 1);
        Assert.Equal(110.0, report.Cell("AM16").GetValue<double>(), precision: 1);
        Assert.Equal(110.0, report.Cell("AN16").GetValue<double>(), precision: 2);
        Assert.Equal(3.5, report.Cell("AO16").GetValue<double>(), precision: 2);

        // 5) 周期 6~10 的拉力/推力均值标签与公式；第 47 行总拉力/总推力公式覆盖全部 10 个周期
        Assert.Equal("拉力均值", report.Cell("X42").GetString());
        Assert.Contains("AVERAGE(Y16:Y28)", report.Cell("Y42").FormulaA1);
        Assert.Equal("推力均值", report.Cell("X43").GetString());
        Assert.Contains("AVERAGE(Y29:Y41)", report.Cell("Y43").FormulaA1);
        Assert.Equal("拉力均值", report.Cell("AN42").GetString());
        Assert.Contains("AVERAGE(AO16:AO28)", report.Cell("AO42").FormulaA1);
        Assert.Equal("推力均值", report.Cell("AN43").GetString());
        Assert.Contains("AVERAGE(AO29:AO41)", report.Cell("AO43").FormulaA1);
        Assert.Equal(3.5, report.Cell("Y42").GetValue<double>(), precision: 2);
        Assert.Contains("AVERAGE(E42,I42,M42,Q42,U42,Y42,AC42,AG42,AK42,AO42)", report.Cell("P47").FormulaA1);
        Assert.Contains("AVERAGE(E43,I43,M43,Q43,U43,Y43,AC43,AG43,AK43,AO43)", report.Cell("T47").FormulaA1);

        // 6) 能耗：累计时间1~5 仅列前 5 期，吸灰总时间覆盖全部 10 期
        Assert.Equal(0.4, report.Cell("D45").GetValue<double>(), precision: 2);
        Assert.Equal(0.4, report.Cell("T45").GetValue<double>(), precision: 2);
        Assert.Equal(4.0, report.Cell("D47").GetValue<double>(), precision: 2);
        Assert.Equal(101.0, report.Cell("D46").GetValue<double>(), precision: 2);
        Assert.Equal(105.0, report.Cell("T46").GetValue<double>(), precision: 2);

        // 7) 图表：保留「周期N移动阻力」系列、按实际数据动态调整坐标轴、粉色网格与右侧图例
        using var zip = ZipFile.OpenRead(xlsxPath);
        var chartEntry = zip.GetEntry("xl/charts/chart1.xml")!;
        using var reader = new StreamReader(chartEntry.Open());
        var chartXml = await reader.ReadToEndAsync();
        for (var cycle = 1; cycle <= 10; cycle++)
        {
            Assert.Contains($"周期{cycle}移动阻力", chartXml);
        }

        Assert.DoesNotContain("周期11移动阻力", chartXml);
        Assert.Equal(10, System.Text.RegularExpressions.Regex.Matches(chartXml, "<c:ser>").Count);
        Assert.Contains("$C$16:$C$41", chartXml);
        Assert.Contains("$E$16:$E$41", chartXml);
        Assert.Contains("$AM$16:$AM$41", chartXml);
        Assert.Contains("$AO$16:$AO$41", chartXml);
        // 位置已减去起始位置 500（数据 70~110），X 轴按数据自适应为 0~120、步长 20
        Assert.Contains("<c:max val=\"120\" />", chartXml);
        Assert.Contains("<c:max val=\"4\" />", chartXml);
        Assert.Contains("<c:min val=\"0\" />", chartXml);
        Assert.Contains("FF99CC", chartXml);
        Assert.Contains("<c:legendPos val=\"r\" />", chartXml);
        Assert.Contains("<c:majorUnit val=\"20\" />", chartXml);
        Assert.Contains("<c:majorUnit val=\"1\" />", chartXml);

        var chart2Entry = zip.GetEntry("xl/charts/chart2.xml")!;
        using var reader2 = new StreamReader(chart2Entry.Open());
        var chart2Xml = await reader2.ReadToEndAsync();
        Assert.Contains("'38048.2 Test Record'!$AM$16:$AM$41", chart2Xml);
        Assert.Equal(10, System.Text.RegularExpressions.Regex.Matches(chart2Xml, "<c:ser>").Count);
        // 英文表图表系列名必须为英文，不能残留模板里的中文「周期N移动阻力」
        for (var cycle = 1; cycle <= 10; cycle++)
        {
            Assert.Contains($"Period {cycle} Force", chart2Xml);
        }

        Assert.DoesNotContain("周期", chart2Xml);
        // 英文表图表轴标题文本框使用英文半角括号
        var drawing2Entry = zip.GetEntry("xl/drawings/drawing2.xml")!;
        using var reader3 = new StreamReader(drawing2Entry.Open());
        var drawing2Xml = await reader3.ReadToEndAsync();
        // 文本框按 run 存储（Force / ( / N / )），校验已用英文半角括号且不再出现全角括号
        Assert.Contains("Force", drawing2Xml);
        Assert.Contains("Location", drawing2Xml);
        Assert.DoesNotContain("（", drawing2Xml);
        Assert.DoesNotContain("）", drawing2Xml);

        // 8) 打印区域扩展到 AO 列，仍为 A4 纵向、按一页缩放
        var printArea = report.PageSetup.PrintAreas.First().RangeAddress.ToString();
        Assert.EndsWith("$B$2:$AO$73", printArea, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(XLPageOrientation.Portrait, report.PageSetup.PageOrientation);
        Assert.Equal(XLPaperSize.A4Paper, report.PageSetup.PaperSize);
    }

    [Fact]
    public async Task ExportService_PositionDecimalPlaces_FormatsExcelAndPdfPositions()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 9,
            SessionName: "能效测试_位置小数位",
            StartTime: new DateTime(2026, 12, 26, 15, 0, 0),
            EndTime: new DateTime(2026, 12, 26, 15, 0, 2),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 2,
            CycleCountAddress: "D3000",
            TargetCycleCount: 1,
            CompletedCycleCount: 1,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018",
            PositionDecimalPlaces: 2,
            TestMode: TestMode.Carpet);

        var samples = new[]
        {
            new MeasurementSample(1, session.StartTime, 100, 1, 123.45, 3.5f, 220f, 8f, 1.7f,
                CycleNumber: 1, CycleElapsedMs: 100, StartPosition: 20.00, EndPosition: 440.00),
            new MeasurementSample(2, session.StartTime.AddMilliseconds(100), 200, 1, 200.50, 3.6f, 220f, 8f, 1.7f,
                CycleNumber: 1, CycleElapsedMs: 200, StartPosition: 20.00, EndPosition: 440.00)
        };

        var xlsxPath = Path.Combine(_tempDir, "position_decimals.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        using var wb = new XLWorkbook(xlsxPath);
        Assert.Equal(2, wb.Worksheets.Count);
        var report = wb.Worksheet("38048.2测试记录");
        Assert.Equal(20d, report.Cell("L9").GetDouble(), precision: 2);
        Assert.Equal(420d, report.Cell("P9").GetDouble(), precision: 2);
        Assert.Equal(100d, report.Cell("B16").GetDouble(), precision: 1);
        // 位置减去 PLC 起始位置 20：123.45 → 103.45、200.50 → 180.50
        Assert.Equal(103.45d, report.Cell("C16").GetDouble(), precision: 2);
        Assert.Equal(1.70d, report.Cell("D16").GetDouble(), precision: 2);
        Assert.Equal(3.50d, report.Cell("E16").GetDouble(), precision: 2);
        Assert.Equal(200d, report.Cell("B17").GetDouble(), precision: 1);
        Assert.Equal(180.50d, report.Cell("C17").GetDouble(), precision: 2);
        Assert.True(report.Cell("C18").IsEmpty());

        var pdfPath = Path.Combine(_tempDir, "position_decimals.pdf");
        await exportService.ExportToPdfAsync(pdfPath, session, samples);
        Assert.True(new FileInfo(pdfPath).Length > 1000);
    }

    [Fact]
    public async Task ExportService_ProgramInfo_UsesIndependentDecimalsForAshSpreadAshPressAndVacuum()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 10,
            SessionName: "能效测试_程序信息",
            StartTime: new DateTime(2026, 12, 26, 16, 0, 0),
            EndTime: new DateTime(2026, 12, 26, 16, 0, 2),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 2,
            CycleCountAddress: "D3000",
            TargetCycleCount: 6,
            CompletedCycleCount: 6,
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018",
            PositionDecimalPlaces: 2,
            AshSpreadStart: 100.25,
            AshSpreadEnd: 200.75,
            AshPressStart: 400.125,
            AshPressEnd: 450.375,
            AshSpreadDecimalPlaces: 1,
            AshPressDecimalPlaces: 3,
            AshSpreadCount: 4,
            AshPressCount: 5);

        var samples = new[]
        {
            new MeasurementSample(1, session.StartTime, 100, 1, 600.45, 3.5f, 220f, 8f, 1.7f,
                CycleNumber: 1, CycleElapsedMs: 100, StartPosition: 500.00, EndPosition: 800.00)
        };

        var xlsxPath = Path.Combine(_tempDir, "program_info.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        using var wb = new XLWorkbook(xlsxPath);
        var report = wb.Worksheet("38048.2测试记录");
        Assert.Equal(100.2d, report.Cell("H8").GetDouble(), precision: 3);
        Assert.Equal(100.5d, report.Cell("L8").GetDouble(), precision: 3);
        Assert.Equal(4, report.Cell("P8").GetValue<int>());
        Assert.Equal(400.125d, report.Cell("T8").GetDouble(), precision: 3);
        Assert.Equal(50.25d, report.Cell("D9").GetDouble(), precision: 3);
        Assert.Equal(5, report.Cell("H9").GetValue<int>());
        Assert.Equal(500d, report.Cell("L9").GetDouble(), precision: 2);
        Assert.Equal(300d, report.Cell("P9").GetDouble(), precision: 2);
        Assert.Equal(6, report.Cell("T9").GetValue<int>());

        var pdfPath = Path.Combine(_tempDir, "program_info.pdf");
        await exportService.ExportToPdfAsync(pdfPath, session, samples);
        Assert.True(new FileInfo(pdfPath).Length > 1000);
    }

    [Fact]
    public async Task ExportService_Excel_MoreThanTenCycles_ExtendsCyclesAndChartInsteadOfTruncating()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 8,
            SessionName: "能效测试_15周期",
            StartTime: new DateTime(2026, 12, 24, 20, 0, 0),
            EndTime: new DateTime(2026, 12, 24, 20, 1, 0),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 30,
            CycleCountAddress: "D3000",
            TargetCycleCount: 15,
            CompletedCycleCount: 15,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018",
            TestMode: TestMode.Carpet,
            BrushWidthMillimeters: 280f,
            CreviceLengthMeters: 1f);

        var samples = new List<MeasurementSample>();
        long index = 0;
        for (var cycle = 1; cycle <= 15; cycle++)
        {
            for (var k = 0; k < 2; k++)
            {
                index++;
                samples.Add(new MeasurementSample(
                    SampleIndex: index,
                    Timestamp: session.StartTime.AddMilliseconds(index * 100),
                    ElapsedMs: index * 100,
                    TriggerValue: 1,
                    Distance: 300 + cycle * 10 + k,
                    Pressure: 3.5f,
                    Voltage: 220f,
                    Current: 8f,
                    Power: 100f + cycle,
                    CycleNumber: cycle,
                    CycleElapsedMs: 200 + k * 200,
                    ScaleWeight: 0f,
                    StartPosition: 250,
                    EndPosition: 600));
            }
        }

        var xlsxPath = Path.Combine(_tempDir, "fifteen_cycles.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);

        using var wb = new XLWorkbook(xlsxPath);
        Assert.Equal(2, wb.Worksheets.Count);
        var report = wb.Worksheet("38048.2测试记录");

        // 周期 11~15 的标题、合并与数据都被写入，不再被截断在 10 个周期
        Assert.Equal("周期：11", report.Cell("AP13").GetString());
        Assert.Equal("周期：15", report.Cell("BF13").GetString());
        Assert.Contains("AP13:AS13", report.MergedRanges.Select(r => r.RangeAddress.ToString()));
        Assert.Contains("BF13:BI13", report.MergedRanges.Select(r => r.RangeAddress.ToString()));
        // 位置减去 PLC 起始位置 250：410 → 160、450 → 200
        Assert.Equal(300 + 11 * 10 - 250, report.Cell("AQ16").GetValue<double>(), precision: 0);
        Assert.Equal(300 + 15 * 10 - 250, report.Cell("BG16").GetValue<double>(), precision: 0);
        Assert.Equal(100 + 15, report.Cell("BH16").GetValue<double>(), precision: 0);
        Assert.Equal(report.Column(4).Width, report.Column(61).Width, precision: 1);
        Assert.Equal("拉力均值", report.Cell("BH42").GetString());
        Assert.Contains("AVERAGE(BI16:BI28)", report.Cell("BI42").FormulaA1);
        Assert.Equal("推力均值", report.Cell("BH43").GetString());
        Assert.Contains("AVERAGE(BI29:BI41)", report.Cell("BI43").FormulaA1);

        // 吸灰总时间覆盖全部 15 个周期（每周期 0.4 s → 6.0 s）
        Assert.Equal(6.0, report.Cell("D47").GetValue<double>(), precision: 2);
        Assert.Contains("BI42", report.Cell("P47").FormulaA1);
        Assert.Contains("BI43", report.Cell("T47").FormulaA1);

        using var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath);
        var chartEntry = zip.GetEntry("xl/charts/chart1.xml")!;
        using var reader = new StreamReader(chartEntry.Open());
        var chartXml = await reader.ReadToEndAsync();
        Assert.Contains("周期11移动阻力", chartXml);
        Assert.Contains("周期15移动阻力", chartXml);
        Assert.Equal(15, System.Text.RegularExpressions.Regex.Matches(chartXml, "<c:ser>").Count);
        Assert.Contains("$BG$16:$BG$41", chartXml);
        Assert.Contains("$BI$16:$BI$41", chartXml);

        var chart2Entry = zip.GetEntry("xl/charts/chart2.xml")!;
        using var reader2 = new StreamReader(chart2Entry.Open());
        var chart2Xml = await reader2.ReadToEndAsync();
        Assert.Contains("Period 15 Force", chart2Xml);
        Assert.DoesNotContain("周期", chart2Xml);
        Assert.Equal(15, System.Text.RegularExpressions.Regex.Matches(chart2Xml, "<c:ser>").Count);

        var printArea = printAreaText(report);
        Assert.EndsWith("!$B$2:$BI$73", printArea, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExportService_ExcelReport_ChartIsSchemaValidWithDistinctSeriesAndDetailSheetIsUsable()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 9,
            SessionName: "能效测试_图表与明细验证",
            StartTime: new DateTime(2026, 12, 24, 21, 0, 0),
            EndTime: new DateTime(2026, 12, 24, 21, 0, 10),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 20,
            CycleCountAddress: "D3000",
            TargetCycleCount: 10,
            CompletedCycleCount: 10,
            ScaleAddress: "D3014",
            StartPositionAddress: "D3016",
            EndPositionAddress: "D3018",
            DustWeight: 1.41f,
            BinEmptyWeight: 407.80f,
            BinAfterWeight: 409.22f,
            TestMode: TestMode.Carpet,
            BrushWidthMillimeters: 280f,
            CreviceLengthMeters: 1f);

        var samples = new List<MeasurementSample>();
        long index = 0;
        for (var cycle = 1; cycle <= 10; cycle++)
        {
            for (var k = 0; k < 2; k++)
            {
                index++;
                samples.Add(new MeasurementSample(
                    SampleIndex: index,
                    Timestamp: session.StartTime.AddMilliseconds(index * 100),
                    ElapsedMs: index * 100,
                    TriggerValue: 1,
                    Distance: 520 + k * 10,
                    Pressure: 3.5f + cycle * 0.01f,
                    Voltage: 220f,
                    Current: 8f,
                    Power: 100f + cycle,
                    CycleNumber: cycle,
                    CycleElapsedMs: 100 + k * 100,
                    ScaleWeight: 0f,
                    StartPosition: 500,
                    EndPosition: 800));
            }
        }

        var xlsxPath = Path.Combine(_tempDir, "chart_and_detail.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);

        using var wb = new XLWorkbook(xlsxPath);
        Assert.Equal(2, wb.Worksheets.Count);
        var report = wb.Worksheet("38048.2测试记录");
        var english = wb.Worksheet("38048.2 Test Record");
        Assert.DoesNotContain(wb.Worksheets, ws => ws.Name == "原始数据明细");

        // 1) 旧版版式：保留模板的打印区域（A4 纵向、一页缩放）、产品编号占位符与网格线
        Assert.EndsWith("!$B$2:$AO$73", printAreaText(report), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(XLPageOrientation.Portrait, report.PageSetup.PageOrientation);
        Assert.Equal(XLPaperSize.A4Paper, report.PageSetup.PaperSize);
        Assert.Equal("—", report.Cell("R3").GetString());
        Assert.True(report.Cell("V43").IsEmpty());
        Assert.DoesNotContain(report.MergedRanges, r => r.RangeAddress.ToString() == "V43:AO43");

        // 2) 周期 10 的数据写入 AL~AO 列（时间 / 位置 / 功率 / 移动阻力），每周期 26 行
        // 位置减去 PLC 起始位置 500：520 → 20、530 → 30
        Assert.Equal("周期：10", report.Cell("AL13").GetString());
        Assert.Equal(100.0, report.Cell("AL16").GetValue<double>(), precision: 1);
        Assert.Equal(20.0, report.Cell("AM16").GetValue<double>(), precision: 1);
        Assert.Equal(110.0, report.Cell("AN16").GetValue<double>(), precision: 2);
        Assert.Equal(3.60, report.Cell("AO16").GetValue<double>(), precision: 2);
        Assert.Equal(200.0, report.Cell("AL17").GetValue<double>(), precision: 1);
        Assert.Equal(30.0, report.Cell("AM17").GetValue<double>(), precision: 1);
        Assert.Equal(300.0, report.Cell("AL18").GetValue<double>(), precision: 1);
        Assert.True(report.Cell("AM18").IsEmpty());
        Assert.Equal(102.0, english.Cell("H16").GetValue<double>(), precision: 2);

        // 3) 图表保留「周期N移动阻力」散点图样式：右侧图例、粉色网格、动态坐标轴，10 个周期各一条系列
        using var zip = ZipFile.OpenRead(xlsxPath);
        var chartEntry = zip.GetEntry("xl/charts/chart1.xml")!;
        using var reader = new StreamReader(chartEntry.Open());
        var chartXml = await reader.ReadToEndAsync();
        for (var cycle = 1; cycle <= 10; cycle++)
        {
            Assert.Contains($"周期{cycle}移动阻力", chartXml);
        }

        Assert.DoesNotContain("周期11移动阻力", chartXml);
        Assert.DoesNotContain("移动阻力曲线", chartXml);
        Assert.Equal(10, System.Text.RegularExpressions.Regex.Matches(chartXml, "<c:ser>").Count);
        Assert.Contains("$C$16:$C$41", chartXml);
        Assert.Contains("$E$16:$E$41", chartXml);
        Assert.Contains("$AM$16:$AM$41", chartXml);
        Assert.Contains("$AO$16:$AO$41", chartXml);
        Assert.Contains("<c:legendPos val=\"r\" />", chartXml);
        Assert.Contains("FF99CC", chartXml);
        // 位置已减去起始位置 500（数据 20~30），X 轴按数据自适应为 0~30
        Assert.Contains("<c:max val=\"30\" />", chartXml);
        Assert.Contains("<c:max val=\"4\" />", chartXml);
        Assert.Contains("<c:min val=\"0\" />", chartXml);
        Assert.DoesNotContain("周期1移动阻力", chartXml);
        Assert.NotNull(zip.GetEntry("xl/charts/chart2.xml"));

        // 4) 第 48~49 行称重结果仍写入旧版位置
        Assert.Equal("地毯吸尘能力：", report.Cell("B48").GetString());
        Assert.Equal(1.41, report.Cell("H49").GetValue<double>(), precision: 2);
        Assert.Equal(407.80, report.Cell("L49").GetValue<double>(), precision: 2);
        Assert.Equal(409.22, report.Cell("P49").GetValue<double>(), precision: 2);
        Assert.Equal(100.71, report.Cell("T49").GetValue<double>(), precision: 2);
    }

    [Fact]
    public void LegacyPdfBuilder_ResistanceChartSvg_IsLocalizedPerLanguage()
    {
        var grid = MakeGrid(
            [300, 100, 200],
            [2.0, 1.0, 1.5]);

        var chineseSvg = LegacyPdfReportBuilder.BuildResistanceChartSvg([grid], "Arial", isChinese: true);
        Assert.Contains("移动阻力（N）", chineseSvg);
        Assert.Contains("位置（mm）", chineseSvg);
        Assert.Contains("周期1移动阻力", chineseSvg);
        Assert.DoesNotContain("周期2移动阻力", chineseSvg);
        Assert.DoesNotContain("功率", chineseSvg);

        var englishSvg = LegacyPdfReportBuilder.BuildResistanceChartSvg([grid], "Arial", isChinese: false);
        Assert.Contains("Resistance (N)", englishSvg);
        Assert.Contains("Location (mm)", englishSvg);
        Assert.Contains("Period 1 Resistance", englishSvg);
        Assert.DoesNotContain("功率", englishSvg);
        Assert.DoesNotContain("位置", englishSvg);
        Assert.DoesNotContain("周期", englishSvg);
        Assert.DoesNotContain("（", englishSvg);

        // 空周期不进入图例，实际只有 1 条系列
        var emptyGrid = MakeGrid([], [], hasValue: false);
        var onlyOneSvg = LegacyPdfReportBuilder.BuildResistanceChartSvg([grid, emptyGrid], "Arial", isChinese: true);
        Assert.Contains("周期1移动阻力", onlyOneSvg);
        Assert.DoesNotContain("周期2移动阻力", onlyOneSvg);
    }

    [Fact]
    public void LegacyPdfChart_ConnectsPointsInAscendingPositionOrderPerBlock()
    {
        // 一个周期内同一段的位置数据不是升序（往返），且第二段（推力）为独立折线
        var grid = MakeTwoBlockGrid();

        var svg = LegacyPdfReportBuilder.BuildResistanceChartSvg([grid], "Arial", isChinese: true);
        var polylines = System.Text.RegularExpressions.Regex.Matches(
            svg,
            "<polyline[^>]*points=\"([^\"]*)\"");
        Assert.Equal(2, polylines.Count);
        foreach (System.Text.RegularExpressions.Match polyline in polylines)
        {
            var xs = polyline.Groups[1].Value
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => double.Parse(p.Split(',')[0], System.Globalization.CultureInfo.InvariantCulture))
                .ToList();
            for (var i = 1; i < xs.Count; i++)
            {
                Assert.True(xs[i] >= xs[i - 1], $"折线点应按位置升序，实际：{string.Join(",", xs)}");
            }
        }
    }

    private static DataExportService.CycleGrid MakeGrid(
        double[] positions,
        double[] forces,
        bool hasValue = true)
    {
        const int rows = 26;
        var times = Enumerable.Range(0, rows).Select(i => (double)((i % 13 + 1) * 100)).ToArray();
        var pos = new double[rows];
        var power = new double[rows];
        var force = new double[rows];
        var has = new bool[rows];
        var timeTexts = new string[rows];
        var posTexts = new string[rows];
        var powerTexts = new string[rows];
        var forceTexts = new string[rows];
        for (var i = 0; i < rows; i++)
        {
            timeTexts[i] = times[i].ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            if (hasValue && i < positions.Length)
            {
                pos[i] = positions[i];
                force[i] = forces[i];
                posTexts[i] = positions[i].ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                forceTexts[i] = forces[i].ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                powerTexts[i] = "0.00";
                has[i] = true;
            }
            else
            {
                posTexts[i] = string.Empty;
                forceTexts[i] = string.Empty;
                powerTexts[i] = string.Empty;
            }
        }

        return new DataExportService.CycleGrid(times, pos, power, force, timeTexts, posTexts, powerTexts, forceTexts, has);
    }

    private static DataExportService.CycleGrid MakeTwoBlockGrid()
    {
        const int rows = 26;
        var positions = new double[rows];
        var forces = new double[rows];
        var has = new bool[rows];
        var timeTexts = new string[rows];
        var posTexts = new string[rows];
        var powerTexts = new string[rows];
        var forceTexts = new string[rows];
        // 第一段（拉力）：位置 300 / 100 / 200 乱序
        int[] firstPos = { 300, 100, 200 };
        for (var i = 0; i < rows; i++)
        {
            timeTexts[i] = ((i % 13 + 1) * 100).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            if (i < firstPos.Length)
            {
                positions[i] = firstPos[i];
                forces[i] = 1 + i * 0.1;
                has[i] = true;
                posTexts[i] = positions[i].ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                forceTexts[i] = forces[i].ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                powerTexts[i] = "0.00";
            }
            else if (i >= 13 && i < 13 + 2)
            {
                var k = i - 13;
                positions[i] = k == 0 ? 520 : 450;
                forces[i] = 2 + k * 0.1;
                has[i] = true;
                posTexts[i] = positions[i].ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                forceTexts[i] = forces[i].ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                powerTexts[i] = "0.00";
            }
            else
            {
                posTexts[i] = string.Empty;
                forceTexts[i] = string.Empty;
                powerTexts[i] = string.Empty;
            }
        }

        var times = Enumerable.Range(0, rows).Select(i => (double)((i % 13 + 1) * 100)).ToArray();
        return new DataExportService.CycleGrid(times, positions, new double[rows], forces, timeTexts, posTexts, powerTexts, forceTexts, has);
    }

    [Fact]
    public async Task Repository_PersistsConfigurableReportHeaderInfo()
    {
        var factory = new TestDbContextFactory(_dbPath);
        var repo = new TestDataRepository(factory);
        await repo.EnsureInitializedAsync();

        var defaults = await repo.GetOrCreateSettingsAsync();
        Assert.Equal("苏州布拉捷有限公司", defaults.ReportCompanyNameChinese);
        Assert.Equal("Suzhou BLG Co.,Ltd", defaults.ReportCompanyNameEnglish);
        Assert.Equal("—", defaults.ReportProductNumber);
        Assert.Equal(string.Empty, defaults.ReportProductName);
        Assert.Equal("OP001", defaults.ReportOperator);
        Assert.Equal(string.Empty, defaults.ReportTestNumberChinese);
        Assert.Equal(string.Empty, defaults.ReportTestNumberEnglish);
        Assert.Equal("实验室", defaults.ReportDepartmentChinese);
        Assert.Equal("Laboratory", defaults.ReportDepartmentEnglish);

        defaults.ReportCompanyNameChinese = "测试公司中文";
        defaults.ReportCompanyNameEnglish = "Test Company EN";
        defaults.ReportProductNumber = "P-100";
        defaults.ReportProductName = "旗舰吸尘器";
        defaults.ReportOperator = "张工";
        defaults.ReportTestNumberChinese = "编号-2026-001";
        defaults.ReportTestNumberEnglish = "No.2026-001";
        defaults.ReportDepartmentChinese = "研发部";
        defaults.ReportDepartmentEnglish = "R&D Lab";
        await repo.SaveSettingsAsync(defaults);

        var reloaded = await repo.GetOrCreateSettingsAsync();
        Assert.Equal("测试公司中文", reloaded.ReportCompanyNameChinese);
        Assert.Equal("Test Company EN", reloaded.ReportCompanyNameEnglish);
        Assert.Equal("P-100", reloaded.ReportProductNumber);
        Assert.Equal("旗舰吸尘器", reloaded.ReportProductName);
        Assert.Equal("张工", reloaded.ReportOperator);
        Assert.Equal("编号-2026-001", reloaded.ReportTestNumberChinese);
        Assert.Equal("No.2026-001", reloaded.ReportTestNumberEnglish);
        Assert.Equal("研发部", reloaded.ReportDepartmentChinese);
        Assert.Equal("R&D Lab", reloaded.ReportDepartmentEnglish);
        Assert.Equal(
            new ReportHeaderInfo("测试公司中文", "Test Company EN", "P-100", "旗舰吸尘器", "张工",
                "编号-2026-001", "No.2026-001", "研发部", "R&D Lab"),
            reloaded.ToReportHeaderInfo());

        var json = DustEfficiencyTest.Core.Storage.SettingsProfileService.Serialize(reloaded);
        var fromJson = DustEfficiencyTest.Core.Storage.SettingsProfileService.Deserialize(json);
        Assert.Equal("测试公司中文", fromJson.ReportCompanyNameChinese);
        Assert.Equal("Test Company EN", fromJson.ReportCompanyNameEnglish);
        Assert.Equal("P-100", fromJson.ReportProductNumber);
        Assert.Equal("旗舰吸尘器", fromJson.ReportProductName);
        Assert.Equal("张工", fromJson.ReportOperator);
        Assert.Equal("编号-2026-001", fromJson.ReportTestNumberChinese);
        Assert.Equal("No.2026-001", fromJson.ReportTestNumberEnglish);
        Assert.Equal("研发部", fromJson.ReportDepartmentChinese);
        Assert.Equal("R&D Lab", fromJson.ReportDepartmentEnglish);
    }

    [Fact]
    public async Task ExportService_ExcelAndPdf_ApplyConfigurableReportHeaderInfo()
    {
        var exportService = new DataExportService();
        var startTime = new DateTime(2026, 12, 29, 14, 0, 0);
        var session = new TestSessionSummary(
            Id: 1,
            SessionName: "报表表头测试",
            StartTime: startTime,
            EndTime: startTime.AddSeconds(2),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 4);
        var samples = Enumerable.Range(1, 4).Select(i => new MeasurementSample(
            SampleIndex: i,
            Timestamp: startTime.AddMilliseconds(i * 100),
            ElapsedMs: i * 100,
            TriggerValue: 1,
            Distance: 100 + i * 50,
            Pressure: 3.5f,
            Voltage: 220f,
            Current: 0.5f,
            Power: 110f,
            CycleNumber: 1,
            CycleElapsedMs: i * 100,
            StartPosition: 100,
            EndPosition: 400)).ToList();

        var headerInfo = new ReportHeaderInfo(
            "测试公司中文", "Test Company EN", "00123", "旗舰吸尘器", "张工",
            "编号-2026-001", "No.2026-001", "研发部", "R&D Lab");
        var xlsxPath = Path.Combine(_tempDir, "custom_header.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples, headerInfo: headerInfo);

        using (var wb = new XLWorkbook(xlsxPath))
        {
            var report = wb.Worksheet("38048.2测试记录");
            var english = wb.Worksheet("38048.2 Test Record");
            Assert.Equal("测试公司中文\n吸尘器吸尘能力测试记录", report.Cell("B2").GetString());
            Assert.Equal("Test Company EN\nVacuum cleaner dust collection performance test record", english.Cell("B2").GetString());
            Assert.Equal("编号-2026-001", report.Cell("R2").GetString());
            Assert.Equal("No.2026-001", english.Cell("R2").GetString());
            Assert.Equal("研发部", report.Cell("R4").GetString());
            Assert.Equal("R&D Lab", english.Cell("R4").GetString());
            // 纯数字编号必须按文本保存，保留前导零
            Assert.Equal("00123", report.Cell("R3").GetString());
            Assert.Equal("00123", english.Cell("R3").GetString());
            Assert.Equal("张工", report.Cell("R6").GetString());
            Assert.Equal("张工", english.Cell("R6").GetString());
            Assert.Equal("程序信息：", report.Cell("B7").GetString());
            Assert.Equal("产品名称", report.Cell("O7").GetString());
            Assert.Equal("旗舰吸尘器", report.Cell("R7").GetString());
            Assert.Equal("Product name", english.Cell("O7").GetString());
            Assert.Equal("旗舰吸尘器", english.Cell("R7").GetString());

            var merges = report.MergedRanges.Select(r => r.RangeAddress.ToString()).ToList();
            Assert.Contains("B7:N7", merges);
            Assert.Contains("O7:Q7", merges);
            Assert.Contains("R7:U7", merges);
            Assert.DoesNotContain("B7:U7", merges);
        }

        var plainPath = Path.Combine(_tempDir, "plain_header.xlsx");
        await exportService.ExportToExcelAsync(plainPath, session, samples);
        using (var wb = new XLWorkbook(plainPath))
        {
            var plainReport = wb.Worksheet("38048.2测试记录");
            var plainEnglish = wb.Worksheet("38048.2 Test Record");
            var merges = plainReport.MergedRanges.Select(r => r.RangeAddress.ToString()).ToList();
            Assert.Contains("B7:U7", merges);
            Assert.DoesNotContain("O7:Q7", merges);
            // 未配置时保持原有行为：测试编号沿用会话名称、测试部门为默认中英文
            Assert.Equal("报表表头测试", plainReport.Cell("R2").GetString());
            Assert.Equal("报表表头测试", plainEnglish.Cell("R2").GetString());
            Assert.Equal("实验室", plainReport.Cell("R4").GetString());
            Assert.Equal("Laboratory", plainEnglish.Cell("R4").GetString());
        }

        var pdfPath = Path.Combine(_tempDir, "custom_header.pdf");
        await exportService.ExportToPdfAsync(pdfPath, session, samples, headerInfo: headerInfo);
        var pdfBytes = await File.ReadAllBytesAsync(pdfPath);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(pdfBytes, 0, 5));
        Assert.True(pdfBytes.Length > 1000);
    }

    [Fact]
    public async Task ExportService_RawTableUsesCyclicTimeGridAndSplitsDirectionBlocks()
    {
        var exportService = new DataExportService();
        var session = new TestSessionSummary(
            Id: 21,
            SessionName: "能效测试_时间网格",
            StartTime: new DateTime(2026, 12, 29, 17, 0, 0),
            EndTime: new DateTime(2026, 12, 29, 17, 0, 10),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 40,
            CycleCountAddress: "D3000",
            TargetCycleCount: 1,
            CompletedCycleCount: 1);

        // 实际 CycleElapsedMs 带抖动、不连续，且每个方向有 20 个点（超过 13 行容量）。
        var samples = new List<MeasurementSample>();
        long index = 0;
        for (var i = 0; i < 20; i++)
        {
            index++;
            samples.Add(new MeasurementSample(
                index, session.StartTime.AddMilliseconds(index * 100.0), index * 100.0, 1,
                700 - i * 35, 120f, 220f, 8f, 1500f,
                CycleNumber: 1, CycleElapsedMs: index * 100.0 + 33.3,
                ScaleWeight: 0f, StartPosition: 0, EndPosition: 0, ForceDirection: ForceDirection.Pull));
        }

        for (var i = 0; i < 20; i++)
        {
            index++;
            samples.Add(new MeasurementSample(
                index, session.StartTime.AddMilliseconds(index * 100.0), index * 100.0, 1,
                800 - i * 40, 130f, 220f, 8f, 1500f,
                CycleNumber: 1, CycleElapsedMs: 2666 + index * 100.0 + 33.3,
                ScaleWeight: 0f, StartPosition: 0, EndPosition: 0, ForceDirection: ForceDirection.Push));
        }

        var xlsxPath = Path.Combine(_tempDir, "cyclic_time_grid.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        using var wb = new XLWorkbook(xlsxPath);
        var report = wb.Worksheet("38048.2测试记录");

        // 时间列固定 100 → 1300 循环两轮，与真实抖动时间无关
        for (var k = 0; k < 13; k++)
        {
            var expectedTime = (k + 1) * 100.0;
            Assert.Equal(expectedTime, report.Cell($"B{16 + k}").GetValue<double>(), precision: 1);
            Assert.Equal(expectedTime, report.Cell($"B{29 + k}").GetValue<double>(), precision: 1);
        }

        // 前 13 行来自拉力段的前 13 个连续采样点（首 700、末 700-12*35=280），
        // 后 13 行来自推力段的前 13 个连续采样点（首 800、末 800-12*40=320）
        Assert.Equal(700.0, report.Cell("C16").GetValue<double>(), precision: 2);
        Assert.Equal(280.0, report.Cell("C28").GetValue<double>(), precision: 2);
        Assert.Equal(800.0, report.Cell("C29").GetValue<double>(), precision: 2);
        Assert.Equal(320.0, report.Cell("C41").GetValue<double>(), precision: 2);
    }

    private static string printAreaText(IXLWorksheet worksheet)
    {
        var area = worksheet.PageSetup.PrintAreas.First();
        var range = area.RangeAddress.ToString();
        if (string.IsNullOrEmpty(range))
        {
            range = string.Empty;
        }

        var sheetName = worksheet.Name;
        return range.StartsWith(sheetName + "!", StringComparison.OrdinalIgnoreCase)
            ? range
            : $"{sheetName}!{range}";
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
                // ignore file handle timing in temp cleanup
            }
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
