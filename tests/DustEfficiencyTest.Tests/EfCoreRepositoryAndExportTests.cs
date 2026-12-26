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
        var reportSheet = wb.Worksheet("能效测试_验证");
        Assert.Equal("能效测试_验证", reportSheet.Cell("R2").GetString());
        Assert.Equal("吸灰器吸灰能力测试", reportSheet.Cell("D8").GetString());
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
        Assert.Equal("周期", detailSheet.Cell(1, 1).GetString());
        Assert.Equal("本次相对时间 (ms)", detailSheet.Cell(1, 4).GetString());
        Assert.Equal("距离 (D3004)", detailSheet.Cell(1, 6).GetString());
        Assert.Equal("是", detailSheet.Cell(2, 9).GetString());
        Assert.Equal(12.6, detailSheet.Cell(3, 14).GetValue<double>(), precision: 2);
        Assert.Equal("施加灰尘重量（g）", detailSheet.Cell(1, 15).GetString());
        Assert.Equal("尘桶净重（g）", detailSheet.Cell(1, 16).GetString());
        Assert.Equal("吸灰后尘桶重量（g）", detailSheet.Cell(1, 17).GetString());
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
        var reportSheet = wb.Worksheet("能效测试_6周期");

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
        var reportSheet = wb.Worksheet("称重测试_001");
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
        await repo.SaveSettingsAsync(settings);

        var saved = await repo.GetOrCreateSettingsAsync();
        Assert.Equal("D260", saved.AshSpreadCountAddress);
        Assert.Equal(PlcDataType.Int32, saved.AshSpreadCountDataType);
        Assert.Equal("D510", saved.AshPressCountAddress);
        Assert.Equal(PlcDataType.Int32, saved.AshPressCountDataType);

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
    public async Task ExportService_ExcludesOutOfPositionRangeSamplesFromExcel()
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

        var xlsxPath = Path.Combine(_tempDir, "valid_only.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        using var wb = new XLWorkbook(xlsxPath);

        var detailSheet = wb.Worksheet("原始数据明细");
        Assert.Equal(3, detailSheet.LastRowUsed()!.RowNumber());
        Assert.Equal(17, detailSheet.LastColumnUsed()!.ColumnNumber());
        Assert.Equal("周期", detailSheet.Cell(1, 1).GetString());
        // 周期列取 PLC 采集次数寄存器值（CycleNumber），而非原始采样序号（SampleIndex）
        Assert.Equal(1, detailSheet.Cell(2, 1).GetValue<int>());
        Assert.Equal(2, detailSheet.Cell(3, 1).GetValue<int>());
        Assert.Equal(100.0, detailSheet.Cell(2, 6).GetValue<double>(), precision: 2);
        Assert.Equal("是", detailSheet.Cell(2, 9).GetString());
        Assert.Equal(250.0, detailSheet.Cell(3, 6).GetValue<double>(), precision: 2);
        Assert.Equal("是", detailSheet.Cell(3, 9).GetString());
        Assert.Equal(11.2, detailSheet.Cell(2, 16).GetValue<double>(), precision: 2);
        Assert.Equal(12.6, detailSheet.Cell(3, 17).GetValue<double>(), precision: 2);

        var reportSheet = wb.Worksheet("有效区间过滤验证");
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
        var reportSheet = wb.Worksheet("三次称重明细验证");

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

        // 程序信息：撒灰/压灰/吸灰各自小数位，次数各自独立读取；单位写法与 Excel 一致为 Hz
        var programRows = PdfReportBuilder.BuildProgramInfoRows(
            new DataExportService.HeaderSummary(
                StartPosition: 20,
                EndPosition: 400,
                Length: 380,
                VacuumCount: 2,
                MaxPower: 2f,
                AveragePower: 1.9f,
                LatestVoltage: 222f,
                AverageVoltage: 221f,
                AshSpreadStart: 100,
                AshSpreadLength: 100,
                AshPressStart: 400,
                AshPressLength: 50,
                AshSpreadDecimalPlaces: 2,
                AshPressDecimalPlaces: 1,
                AshSpreadCount: 4,
                AshPressCount: 5),
            positionDecimalPlaces: 0);
        Assert.Equal(new[] { "撒灰", "100.00", "100.00", "4" }, programRows[0]);
        Assert.Equal(new[] { "压灰", "400.0", "50.0", "5" }, programRows[1]);
        Assert.Equal(new[] { "吸灰", "20", "380", "2" }, programRows[2]);
        Assert.Equal("工作频率（Hz）", PdfReportBuilder.ElectricalHeaders[1]);

        // PDF 明细表列头：第一列为「周期」（取 PLC 采集次数寄存器值），已移除「采集次数」「触发」「电子秤 (串口)」
        var detailHeaders = PdfReportBuilder.GetRawDetailHeaders();
        Assert.Equal(
            new[] { "周期", "采集时间", "本次相对时间 (ms)", "距离", "起始位置", "结束位置", "移动阻力", "电压", "电流", "功率" },
            detailHeaders);
        Assert.DoesNotContain("采集次数", detailHeaders);
        Assert.DoesNotContain("触发", detailHeaders);
        Assert.DoesNotContain("电子秤 (串口)", detailHeaders);

        // PDF 中的移动阻力曲线：每个周期一条折线（polyline）+ 数据点标记，图例与坐标轴标题齐全
        var validSamples = samples.Where(s => s.IsInPositionRange).ToList();
        var chartSvg = PdfReportBuilder.BuildResistanceChartSvg(validSamples);
        Assert.Contains("<svg", chartSvg);
        Assert.Contains("移动阻力曲线（N）", chartSvg);
        Assert.Contains("位置（mm）", chartSvg);
        Assert.Contains("周期1移动阻力", chartSvg);
        Assert.Contains("周期2移动阻力", chartSvg);
        Assert.DoesNotContain("周期3移动阻力", chartSvg);
        Assert.Contains("<polyline", chartSvg);

        // 大量采样点：多页 + 跨页表格 + 全部 6 个周期都出现在图表图例中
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
        var manyBytes = await File.ReadAllBytesAsync(manyPdfPath);
        Assert.True(manyBytes.Length > bytes.Length);

        // 6 个周期的图表：图例包含周期 1~6
        var manyChartSvg = PdfReportBuilder.BuildResistanceChartSvg(manySamples);
        for (var cycle = 1; cycle <= 6; cycle++)
        {
            Assert.Contains($"周期{cycle}移动阻力", manyChartSvg);
        }

        Assert.DoesNotContain("周期7移动阻力", manyChartSvg);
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
        var report = wb.Worksheet("能效测试_模板缺陷验证");
        var detail = wb.Worksheet("原始数据明细");

        // 1) 模板残留的空 Sheet2 已移除；主表名改为实际会话名（不再是模板默认的「60312测试记录」）
        Assert.Equal(2, wb.Worksheets.Count);
        Assert.DoesNotContain(wb.Worksheets, ws => ws.Name == "Sheet2");
        Assert.Equal("能效测试_模板缺陷验证", report.Name);
        Assert.Equal("原始数据明细", detail.Name);
        Assert.EndsWith("能效测试_模板缺陷验证!$B$2:$AO$71", printAreaText(report), StringComparison.OrdinalIgnoreCase);

        // 2) 标题不再带前导换行；单位写法与标签空格已修正
        Assert.Equal("吸灰器吸灰能力测试记录", report.Cell("B2").GetString());
        Assert.Equal("工作频率（Hz）", report.Cell("F11").GetString());
        Assert.Equal("额定功率（W）", report.Cell("N11").GetString());
        Assert.Equal("测试电压（V）", report.Cell("R11").GetString());

        // 3) 周期 6~10 的样式、合并、列宽与周期 1~5 一致
        foreach (var mergeRef in new[] { "V13:Y13", "Z13:AC13", "AD13:AG13", "AH13:AK13", "AL13:AO13" })
        {
            Assert.Contains(mergeRef, report.MergedRanges.Select(r => r.RangeAddress.ToString()));
        }

        // 周期 6（V~Y）的格式与周期 1（B~E）一致：时间列、位置列、功率列、移动阻力列
        Assert.Equal(report.Cell("B16").Style.NumberFormat.Format, report.Cell("V16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("C16").Style.NumberFormat.Format, report.Cell("W16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("D16").Style.NumberFormat.Format, report.Cell("X16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("E16").Style.NumberFormat.Format, report.Cell("Y16").Style.NumberFormat.Format);
        Assert.Equal(report.Cell("D16").Style.Border.BottomBorder, report.Cell("X16").Style.Border.BottomBorder);
        Assert.Equal(report.Cell("D16").Style.Alignment.Horizontal, report.Cell("X16").Style.Alignment.Horizontal);
        Assert.Equal(report.Cell("C16").Style.Border.RightBorder, report.Cell("W16").Style.Border.RightBorder);
        Assert.Equal(report.Column(4).Width, report.Column(24).Width, precision: 1);

        // 4) 原始数据的时间列显示 1 位小数（0.0_），与明细的「本次相对时间 (ms)」精度一致
        Assert.Equal("0.0_ ", report.Cell("B16").Style.NumberFormat.Format);
        Assert.Equal("0.0_ ", report.Cell("V16").Style.NumberFormat.Format);
        Assert.Equal("0.0_ ", report.Cell("AL16").Style.NumberFormat.Format);
        Assert.Equal(200.0, report.Cell("B16").GetValue<double>(), precision: 1);
        Assert.Equal(200.0, detail.Cell("D2").GetValue<double>(), precision: 1);
        Assert.Equal(400.0, report.Cell("B17").GetValue<double>(), precision: 1);
        Assert.Equal(400.0, detail.Cell("D3").GetValue<double>(), precision: 1);

        // 5) 「吸灰总时间」覆盖全部 10 个周期（每个周期 0.4 s → 4.0 s）；
        //    「累计时间1~5」按模板布局只列前 5 个周期（合计 2.0 s）
        Assert.Equal(4.0, report.Cell("D45").GetValue<double>(), precision: 1);
        Assert.Equal(2.0, report.Cell("D43").GetValue<double>() +
            report.Cell("H43").GetValue<double>() +
            report.Cell("L43").GetValue<double>() +
            report.Cell("P43").GetValue<double>() +
            report.Cell("T43").GetValue<double>(), precision: 1);

        // 6) 周期 6~10 的列已写入数据且有边框
        Assert.Equal("周期：6", report.Cell("V13").GetString());
        Assert.Equal("周期：10", report.Cell("AL13").GetString());
        Assert.Equal(570.0, report.Cell("W16").GetValue<double>(), precision: 1);

        // 7) 图表为位置-移动阻力，数据源覆盖全部 10 个周期与实际数据区，且不再引用旧范围
        using var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath);
        var chartEntry = zip.GetEntry("xl/charts/chart1.xml")!;
        using var reader = new StreamReader(chartEntry.Open());
        var chartXml = await reader.ReadToEndAsync();
        Assert.Contains("能效测试_模板缺陷验证!$C$16:$C$41", chartXml);
        Assert.Contains("能效测试_模板缺陷验证!$E$16:$E$41", chartXml);
        Assert.Contains("能效测试_模板缺陷验证!$AM$16:$AM$41", chartXml);
        Assert.Contains("能效测试_模板缺陷验证!$AO$16:$AO$41", chartXml);
        Assert.DoesNotContain("能效测试_模板缺陷验证!$D$16:$D$41", chartXml);
        Assert.DoesNotContain("能效测试_模板缺陷验证!$AN$16:$AN$41", chartXml);
        Assert.Contains("周期10移动阻力", chartXml);
        Assert.DoesNotContain("$C$16:$C$38", chartXml);

        // 8) 打印区域扩展到 AO 列
        var printArea = report.PageSetup.PrintAreas.First().RangeAddress.ToString();
        Assert.EndsWith(":$AO$71", printArea, StringComparison.OrdinalIgnoreCase);

        // 9) 明细表：表头加粗、列宽不再是默认窄列
        Assert.True(detail.Cell(1, 1).Style.Font.Bold);
        Assert.True(detail.Column(4).Width > 12);
        Assert.Equal("移动阻力 (D3006)", detail.Cell(1, 10).GetString());

        // 10) 图表为位置-移动阻力，坐标轴范围不再写死为 0~700 / 600~2400，而是按实际数据（位置 520~611、移动阻力 3.5）计算
        var axisMatches = System.Text.RegularExpressions.Regex.Matches(chartXml, "<c:(min|max) val=\"([^\"]+)\"");
        var axisValues = axisMatches.Cast<System.Text.RegularExpressions.Match>()
            .Select(m => double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        Assert.DoesNotContain(700d, axisValues);
        Assert.DoesNotContain(2400d, axisValues);
        Assert.Contains(620d, axisValues); // 位置 520~611 → 520~620，步长 20
        Assert.Contains(4d, axisValues); // 移动阻力 3.5 → 0~4，步长 1
        Assert.Contains("<c:majorUnit val=\"20\" />", chartXml);
        Assert.Contains("<c:majorUnit val=\"1\" />", chartXml);
        Assert.Contains("周期10移动阻力", chartXml);

        // 11) Excel 主表不再残留模板示例数据：只有 10 个周期，第 36~41 行（模板中周期4/5的残留区）为空
        for (var row = 36; row <= 41; row++)
        {
            foreach (var col in new[] { "B", "C", "D", "E", "N", "R" })
            {
                Assert.True(
                    report.Cell($"{col}{row}").IsEmpty(),
                    $"{col}{row} 应为空，实际为 {report.Cell($"{col}{row}").GetString()}");
            }
        }

        // 12) idx/order 为顺序值（模板前两个系列原本写反）
        Assert.Contains("<c:idx val=\"0\" />", chartXml);
        Assert.Contains("<c:order val=\"0\" />", chartXml);
        Assert.Contains("<c:idx val=\"9\" />", chartXml);
        Assert.Contains("<c:order val=\"9\" />", chartXml);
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
        var report = wb.Worksheet("能效测试_位置小数位");
        var detail = wb.Worksheet("原始数据明细");
        Assert.Equal(20d, report.Cell("L9").GetDouble(), precision: 2);
        Assert.Equal(420d, report.Cell("P9").GetDouble(), precision: 2);
        Assert.Equal(123.45d, detail.Cell("F2").GetDouble(), precision: 2);
        Assert.Equal(20d, detail.Cell("G2").GetDouble(), precision: 2);
        Assert.Equal(440d, detail.Cell("H2").GetDouble(), precision: 2);
        Assert.Equal(123.45d, report.Cell("C16").GetDouble(), precision: 2);

        var pdfPath = Path.Combine(_tempDir, "position_decimals.pdf");
        await exportService.ExportToPdfAsync(pdfPath, session, samples);
        Assert.True(new FileInfo(pdfPath).Length > 1000);
        var rows = PdfReportBuilder.BuildProgramInfoRows(
            new DataExportService.HeaderSummary(20, 440, 420, 1, 2f, 1.8f, 220f, 220f), 2);
        Assert.Equal(new[] { "吸灰", "20.00", "420.00", "1" }, rows[2]);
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
        var report = wb.Worksheet(session.SessionName);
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
        var report = wb.Worksheet("能效测试_15周期");

        // 周期 11~15 的标题、合并与数据都被写入，不再被截断在 10 个周期
        Assert.Equal("周期：11", report.Cell("AP13").GetString());
        Assert.Equal("周期：15", report.Cell("BF13").GetString());
        Assert.Contains("AP13:AS13", report.MergedRanges.Select(r => r.RangeAddress.ToString()));
        Assert.Contains("BF13:BI13", report.MergedRanges.Select(r => r.RangeAddress.ToString()));
        Assert.Equal(300 + 11 * 10, report.Cell("AQ16").GetValue<double>(), precision: 0);
        Assert.Equal(300 + 15 * 10, report.Cell("BG16").GetValue<double>(), precision: 0);
        Assert.Equal(100 + 15, report.Cell("BH16").GetValue<double>(), precision: 0);
        Assert.Equal(report.Column(4).Width, report.Column(61).Width, precision: 1);

        using var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath);
        var chartEntry = zip.GetEntry("xl/charts/chart1.xml")!;
        using var reader = new StreamReader(chartEntry.Open());
        var chartXml = await reader.ReadToEndAsync();
        Assert.Contains("周期11移动阻力", chartXml);
        Assert.Contains("周期15移动阻力", chartXml);
        Assert.Equal(15, System.Text.RegularExpressions.Regex.Matches(chartXml, "<c:ser>").Count);

        var printArea = printAreaText(report);
        Assert.EndsWith("!$B$2:$BI$71", printArea, StringComparison.OrdinalIgnoreCase);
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
        var report = wb.Worksheet("能效测试_图表与明细验证");
        var detail = wb.Worksheet("原始数据明细");

        // 1) 主表冻结在数据区第一行（A16）、打印标题行为 1~15、页脚含页码域
        Assert.Equal(15, report.SheetView.SplitRow);
        Assert.Equal(1, report.PageSetup.FirstRowToRepeatAtTop);
        Assert.Equal(15, report.PageSetup.LastRowToRepeatAtTop);
        Assert.Contains("&P", report.PageSetup.Footer.GetText(XLHFOccurrence.OddPages));

        // 2) 图表：series 全部位于 dLbls/axId 之前（schema 顺序），且 10 个周期颜色互不相同
        using var zip = ZipFile.OpenRead(xlsxPath);
        var chartEntry = zip.GetEntry("xl/charts/chart1.xml")!;
        using var reader = new StreamReader(chartEntry.Open());
        var chartXml = await reader.ReadToEndAsync();
        Assert.Contains("周期10移动阻力", chartXml);
        Assert.Contains("移动阻力曲线", chartXml);
        Assert.Contains("<c:legendPos val=\"b\" />", chartXml);
        Assert.Contains("<c:overlay val=\"0\" />", chartXml);
        Assert.DoesNotContain("FF99CC", chartXml);
        var lastSerIndex = chartXml.LastIndexOf("<c:ser>", StringComparison.Ordinal);
        var dLblsIndex = chartXml.IndexOf("<c:dLbls>", StringComparison.Ordinal);
        var axIdIndex = chartXml.IndexOf("<c:axId ", StringComparison.Ordinal);
        Assert.True(lastSerIndex < dLblsIndex, "所有系列必须位于 dLbls 之前");
        Assert.True(lastSerIndex < axIdIndex, "所有系列必须位于 axId 之前");

        // 3) 主表补充说明：周期数 > 5 时在 V43/AO43 合并区提示前 5 周期明细与总计口径；产品编号占位符与 PDF 一致
        Assert.Equal("—", report.Cell("R3").GetString());
        Assert.Contains(report.MergedRanges, r => r.RangeAddress.ToString() == "V43:AO43");
        Assert.Contains("前 5 个周期", report.Cell("V43").GetString());

        // 4) 明细表：冻结表头、自动筛选、采集时间为真正的日期时间数值、列宽容纳表头、称重列 2 位小数
        Assert.Equal(1, detail.SheetView.SplitRow);
        Assert.Equal("A1:Q21", detail.AutoFilter.Range.RangeAddress.ToString());
        Assert.Equal(XLDataType.DateTime, detail.Cell("C2").DataType);
        var timestamp = detail.Cell("C2").GetDateTime();
        Assert.Equal(new DateTime(2026, 12, 24, 21, 0, 0, 100), timestamp);
        Assert.Equal("yyyy-mm-dd hh:mm:ss.000", detail.Cell("C2").Style.NumberFormat.Format);
        // ClosedXML 读取列宽时会扣除约 0.71 的单元格内边距，这里按 19/18/20 减去内边距后的值断言
        Assert.True(detail.Column(4).Width >= 18);
        Assert.True(detail.Column(10).Width >= 17);
        Assert.True(detail.Column(15).Width >= 19);
        Assert.Equal("0.00", detail.Cell("O2").Style.NumberFormat.Format);
        Assert.Equal("0.00", detail.Cell("Q2").Style.NumberFormat.Format);
        Assert.Equal(1.41, detail.Cell("O2").GetValue<double>(), precision: 2);
        Assert.Equal(407.80, detail.Cell("P2").GetValue<double>(), precision: 2);
        Assert.Equal(409.22, detail.Cell("Q2").GetValue<double>(), precision: 2);
        Assert.Equal(1, detail.PageSetup.FirstRowToRepeatAtTop);
        Assert.Equal(1, detail.PageSetup.LastRowToRepeatAtTop);
    }

    [Fact]
    public void PdfReport_ChartConnectsPointsInAscendingPositionOrder()
    {
        // 一个周期内位置先增大后减小（往返），PDF 图表应按位置升序连线，避免折返
        var samples = new List<MeasurementSample>
        {
            new(1, new DateTime(2026, 12, 24, 19, 0, 0, 100), 100, 1, 520, 3.1f, 220f, 8f, 10f, 1, 100, 0f, 500, 800),
            new(2, new DateTime(2026, 12, 24, 19, 0, 0, 200), 200, 1, 700, 3.2f, 220f, 8f, 10f, 1, 200, 0f, 500, 800),
            new(3, new DateTime(2026, 12, 24, 19, 0, 0, 300), 300, 1, 600, 3.3f, 220f, 8f, 10f, 1, 300, 0f, 500, 800),
            new(4, new DateTime(2026, 12, 24, 19, 0, 0, 400), 400, 1, 540, 3.4f, 220f, 8f, 10f, 1, 400, 0f, 500, 800)
        };

        var svg = PdfReportBuilder.BuildResistanceChartSvg(samples);
        var polyline = System.Text.RegularExpressions.Regex.Match(
            svg,
            "<polyline[^>]*points=\"([^\"]*)\"");
        Assert.True(polyline.Success, "应输出 polyline");
        var xs = polyline.Groups[1].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => double.Parse(p.Split(',')[0], System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        Assert.Equal(4, xs.Count);
        for (var i = 1; i < xs.Count; i++)
        {
            Assert.True(xs[i] >= xs[i - 1], $"折线点应按位置升序，实际：{string.Join(",", xs)}");
        }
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
