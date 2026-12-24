using System.IO;
using System.IO.Compression;
using ClosedXML.Excel;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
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
        Assert.Equal(100, defaultSettings.SampleIntervalMs);
        Assert.Equal("D3000", defaultSettings.CycleCountAddress);
        Assert.Equal(PlcDataType.UInt32, defaultSettings.CycleCountDataType);
        Assert.Equal("D3002", defaultSettings.TriggerAddress);
        Assert.Equal(PlcDataType.Int32, defaultSettings.TriggerDataType);
        Assert.Equal("D3004", defaultSettings.DistanceAddress);
        Assert.Equal("D3006", defaultSettings.PressureAddress);
        Assert.Equal("D3008", defaultSettings.VoltageAddress);
        Assert.Equal("D3010", defaultSettings.CurrentAddress);
        Assert.Equal("D3012", defaultSettings.PowerAddress);
        Assert.Equal("D3014", defaultSettings.ScaleAddress);
        Assert.Equal("D3016", defaultSettings.StartPositionAddress);
        Assert.Equal("D3018", defaultSettings.EndPositionAddress);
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
        defaultSettings.SampleIntervalMs = 200;
        defaultSettings.TestMode = TestMode.FloorCrevice;
        defaultSettings.BrushWidthMillimeters = 300f;
        defaultSettings.CreviceLengthMeters = 2f;
        defaultSettings.ScalePortName = "COM8";
        defaultSettings.ReportOutputDirectory = "CustomReports";
        await repo.SaveSettingsAsync(defaultSettings);

        var reloaded = await repo.GetOrCreateSettingsAsync();
        Assert.Equal("D3020", reloaded.DistanceAddress);
        Assert.Equal(200, reloaded.SampleIntervalMs);
        Assert.Equal(TestMode.FloorCrevice, reloaded.TestMode);
        Assert.Equal(300f, reloaded.BrushWidthMillimeters);
        Assert.Equal("COM8", reloaded.ScalePortName);
        Assert.Equal("CustomReports", reloaded.ReportOutputDirectory);

        var session = await repo.CreateSessionAsync(DateTime.Now, reloaded, targetCycleCount: 2);
        var batch = new List<MeasurementSample>
        {
            new(1, DateTime.Now, 0, 1, 100, 120.5f, 220.1f, 8.2f, 1.80f, CycleNumber: 1, CycleElapsedMs: 0, ScaleWeight: 12.3f, StartPosition: 50, EndPosition: 500),
            new(2, DateTime.Now.AddMilliseconds(200), 200, 1, 150, 132.4f, 221.3f, 8.6f, 1.90f, CycleNumber: 2, CycleElapsedMs: 0, ScaleWeight: 13.8f, StartPosition: 50, EndPosition: 500)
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
    public async Task ExportService_WritesValidCsvAndExcelFiles()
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

        var csvPath = Path.Combine(_tempDir, "export.csv");
        await exportService.ExportToCsvAsync(csvPath, session, samples);
        var csvLines = await File.ReadAllLinesAsync(csvPath);
        Assert.Equal(3, csvLines.Length);
        Assert.DoesNotContain(csvLines, line => line.StartsWith("#"));
        Assert.Equal(
            "触发,距离,起始位置,结束位置,压力,电压,电流,功率,电子秤(串口),施加灰尘重量（g）,尘桶净重（g）,吸尘后尘桶重量（g）",
            csvLines[0]);
        Assert.Equal("1,50,20,400,110.2500,220.0000,8.5000,1.8700,11.2000,0.00,11.20,12.60", csvLines[1]);
        Assert.Equal("1,100,20,400,130.7500,222.0000,9.0000,2.0000,12.6000,0.00,11.20,12.60", csvLines[2]);

        var xlsxPath = Path.Combine(_tempDir, "export.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        Assert.True(File.Exists(xlsxPath));

        using var wb = new XLWorkbook(xlsxPath);
        var reportSheet = wb.Worksheet("60312测试记录");
        Assert.Equal("能效测试_验证", reportSheet.Cell("R2").GetString());
        Assert.Equal("吸尘器吸尘能力测试", reportSheet.Cell("D8").GetString());
        Assert.Equal(20.0, reportSheet.Cell("L9").GetValue<double>(), precision: 2);
        Assert.Equal(380.0, reportSheet.Cell("P9").GetValue<double>(), precision: 2);
        Assert.Equal(2, reportSheet.Cell("T9").GetValue<int>());

        // Cycle 1 (B..E) and Cycle 2 (F..I) horizontal template rows starting at row 16
        Assert.Equal(100.0, reportSheet.Cell("B16").GetValue<double>(), precision: 1);
        Assert.Equal(50.0, reportSheet.Cell("C16").GetValue<double>(), precision: 2);
        Assert.Equal(1.87, reportSheet.Cell("D16").GetValue<double>(), precision: 2);
        Assert.Equal(110.25, reportSheet.Cell("E16").GetValue<double>(), precision: 2);

        Assert.Equal(50.0, reportSheet.Cell("F16").GetValue<double>(), precision: 1);
        Assert.Equal(100.0, reportSheet.Cell("G16").GetValue<double>(), precision: 2);
        Assert.Equal(2.00, reportSheet.Cell("H16").GetValue<double>(), precision: 2);
        Assert.Equal(130.75, reportSheet.Cell("I16").GetValue<double>(), precision: 2);

        // Footer summary & scale weight cells
        Assert.Equal(0.1, reportSheet.Cell("D43").GetValue<double>(), precision: 1);
        Assert.Equal(1.87, reportSheet.Cell("D44").GetValue<double>(), precision: 2);
        Assert.Equal(2.00, reportSheet.Cell("H44").GetValue<double>(), precision: 2);
        Assert.Equal(11.2, reportSheet.Cell("H47").GetValue<double>(), precision: 2);
        Assert.Equal(12.6, reportSheet.Cell("L47").GetValue<double>(), precision: 2);

        // Detail sheet has 17 raw columns (整体相对时间 removed, three weighing results appended per row)
        var detailSheet = wb.Worksheet("原始数据明细");
        Assert.Equal(17, detailSheet.LastColumnUsed()!.ColumnNumber());
        Assert.Equal("本次相对时间 (ms)", detailSheet.Cell(1, 4).GetString());
        Assert.Equal("距离 (D3004)", detailSheet.Cell(1, 6).GetString());
        Assert.Equal("是", detailSheet.Cell(2, 9).GetString());
        Assert.Equal(12.6, detailSheet.Cell(3, 14).GetValue<double>(), precision: 2);
        Assert.Equal("施加灰尘重量（g）", detailSheet.Cell(1, 15).GetString());
        Assert.Equal("尘桶净重（g）", detailSheet.Cell(1, 16).GetString());
        Assert.Equal("吸尘后尘桶重量（g）", detailSheet.Cell(1, 17).GetString());
        Assert.Equal(0.0, detailSheet.Cell(2, 15).GetValue<double>(), precision: 2);
        Assert.Equal(11.2, detailSheet.Cell(2, 16).GetValue<double>(), precision: 2);
        Assert.Equal(12.6, detailSheet.Cell(3, 17).GetValue<double>(), precision: 2);

        // Embedded template chart must remain intact
        using var zip = ZipFile.OpenRead(xlsxPath);
        Assert.Contains(zip.Entries, e => e.FullName == "xl/charts/chart1.xml");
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
        var reportSheet = wb.Worksheet("60312测试记录");

        // Footer row 42 label must remain intact and row 41 must hold the last resampled point of Cycle 1
        Assert.Equal("能耗：", reportSheet.Cell("B42").GetString());
        Assert.Equal(410.0, reportSheet.Cell("C41").GetValue<double>(), precision: 1);

        // Cycle 6 written to columns V..Y
        Assert.Equal("周期：6", reportSheet.Cell("V13").GetString());
        Assert.Equal(600.0, reportSheet.Cell("W16").GetValue<double>(), precision: 2);
        Assert.Equal(1600.0, reportSheet.Cell("X16").GetValue<double>(), precision: 2);
        Assert.Equal(140.0, reportSheet.Cell("Y16").GetValue<double>(), precision: 2);

        // Raw detail sheet holds all 45 rows (+ 1 header row)
        var detailSheet = wb.Worksheet("原始数据明细");
        Assert.Equal(46, detailSheet.LastRowUsed()!.RowNumber());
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
        var reportSheet = wb.Worksheet("60312测试记录");
        Assert.Equal(1.41, reportSheet.Cell("D47").GetValue<double>(), precision: 2);
        Assert.Equal(407.80, reportSheet.Cell("H47").GetValue<double>(), precision: 2);
        Assert.Equal(409.22, reportSheet.Cell("L47").GetValue<double>(), precision: 2);
        Assert.Equal(1.42, reportSheet.Cell("P47").GetValue<double>(), precision: 2);
        Assert.Equal(100.71, reportSheet.Cell("T47").GetValue<double>(), precision: 2);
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
        }

        await repo.EnsureInitializedAsync();

        var upgradedSettings = await repo.GetOrCreateSettingsAsync();
        var (upgradedSession, upgradedSamples) = await repo.GetSessionSamplesAsync(session.Id);
        Assert.Equal("D3000", upgradedSettings.CycleCountAddress);
        Assert.Equal("D3002", upgradedSettings.TriggerAddress);
        Assert.Equal("D3004", upgradedSettings.DistanceAddress);
        Assert.Equal("D3014", upgradedSettings.ScaleAddress);
        Assert.Equal("D3016", upgradedSettings.StartPositionAddress);
        Assert.Equal("D3018", upgradedSettings.EndPositionAddress);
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
        Assert.Single(upgradedSamples);
        Assert.Equal(1, upgradedSamples[0].CycleNumber);
        Assert.Equal(0, upgradedSamples[0].CycleElapsedMs);
    }

    [Fact]
    public async Task ExportService_ExcludesOutOfPositionRangeSamplesFromCsvAndExcel()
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
            new(1, new DateTime(2026, 12, 24, 10, 0, 0, 50), 50.0, 1, 10, 999f, 220f, 8f, 9999f, 1, 50, 999f, 20, 400),
            new(2, new DateTime(2026, 12, 24, 10, 0, 0, 75), 75.0, 1, 20, 999f, 220f, 8f, 9999f, 1, 75, 999f, 20, 400),
            new(3, new DateTime(2026, 12, 24, 10, 0, 0, 100), 100.0, 1, 100, 120.25f, 220f, 8.5f, 1500f, 1, 100, 11.2f, 20, 400),
            new(4, new DateTime(2026, 12, 24, 10, 0, 0, 150), 150.0, 1, 400, 999f, 220f, 8f, 9999f, 2, 50, 999f, 20, 400),
            new(5, new DateTime(2026, 12, 24, 10, 0, 0, 200), 200.0, 1, 250, 130.75f, 222f, 9f, 2000f, 2, 200, 12.6f, 20, 400)
        };

        var csvPath = Path.Combine(_tempDir, "valid_only.csv");
        await exportService.ExportToCsvAsync(csvPath, session, samples);
        var csvLines = await File.ReadAllLinesAsync(csvPath);
        Assert.Equal(3, csvLines.Length);
        Assert.StartsWith("1,100,20,400,120.2500", csvLines[1]);
        Assert.StartsWith("1,250,20,400,130.7500", csvLines[2]);

        var xlsxPath = Path.Combine(_tempDir, "valid_only.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        using var wb = new XLWorkbook(xlsxPath);

        var detailSheet = wb.Worksheet("原始数据明细");
        Assert.Equal(3, detailSheet.LastRowUsed()!.RowNumber());
        Assert.Equal(17, detailSheet.LastColumnUsed()!.ColumnNumber());
        Assert.Equal(100.0, detailSheet.Cell(2, 6).GetValue<double>(), precision: 2);
        Assert.Equal("是", detailSheet.Cell(2, 9).GetString());
        Assert.Equal(250.0, detailSheet.Cell(3, 6).GetValue<double>(), precision: 2);
        Assert.Equal("是", detailSheet.Cell(3, 9).GetString());
        Assert.Equal(11.2, detailSheet.Cell(2, 16).GetValue<double>(), precision: 2);
        Assert.Equal(12.6, detailSheet.Cell(3, 17).GetValue<double>(), precision: 2);

        var reportSheet = wb.Worksheet("60312测试记录");
        Assert.Equal(100.0, reportSheet.Cell("C16").GetValue<double>(), precision: 2);
        Assert.Equal(250.0, reportSheet.Cell("G16").GetValue<double>(), precision: 2);
        Assert.Equal(0.3, reportSheet.Cell("D45").GetValue<double>(), precision: 1);
        Assert.Equal(1500.0, reportSheet.Cell("D44").GetValue<double>(), precision: 2);
        Assert.Equal(2000.0, reportSheet.Cell("H44").GetValue<double>(), precision: 2);
        Assert.Equal(11.2, reportSheet.Cell("H47").GetValue<double>(), precision: 2);
        Assert.Equal(12.6, reportSheet.Cell("L47").GetValue<double>(), precision: 2);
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
        var detailSheet = wb.Worksheet("原始数据明细");
        var reportSheet = wb.Worksheet("60312测试记录");

        Assert.Equal("施加灰尘重量（g）", detailSheet.Cell(1, 15).GetString());
        Assert.Equal("干布净重（g）", detailSheet.Cell(1, 16).GetString());
        Assert.Equal("擦拭后干布重（g）", detailSheet.Cell(1, 17).GetString());
        foreach (var row in new[] { 2, 3 })
        {
            Assert.Equal(1.41, detailSheet.Cell(row, 15).GetValue<double>(), precision: 2);
            Assert.Equal(407.80, detailSheet.Cell(row, 16).GetValue<double>(), precision: 2);
            Assert.Equal(409.22, detailSheet.Cell(row, 17).GetValue<double>(), precision: 2);
        }

        Assert.Equal(1.41, reportSheet.Cell("D47").GetValue<double>(), precision: 2);
        Assert.Equal(407.80, reportSheet.Cell("H47").GetValue<double>(), precision: 2);
        Assert.Equal(409.22, reportSheet.Cell("L47").GetValue<double>(), precision: 2);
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
