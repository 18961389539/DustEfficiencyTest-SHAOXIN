using System.IO;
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

        defaultSettings.DistanceAddress = "D3020";
        defaultSettings.SampleIntervalMs = 200;
        await repo.SaveSettingsAsync(defaultSettings);

        var reloaded = await repo.GetOrCreateSettingsAsync();
        Assert.Equal("D3020", reloaded.DistanceAddress);
        Assert.Equal(200, reloaded.SampleIntervalMs);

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
        var csvText = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("采集次数", csvText);
        Assert.Contains("距离(D3004)", csvText);
        Assert.Contains("压力(D3006)", csvText);
        Assert.Contains("电子秤(D3014)", csvText);
        Assert.Contains("110.2500", csvText);

        var xlsxPath = Path.Combine(_tempDir, "export.xlsx");
        await exportService.ExportToExcelAsync(xlsxPath, session, samples);
        Assert.True(File.Exists(xlsxPath));

        using var wb = new XLWorkbook(xlsxPath);
        Assert.Equal(2, wb.Worksheets.Count);
        var dataSheet = wb.Worksheet("测试数据");
        Assert.Equal("采集次数", dataSheet.Cell(1, 2).GetString());
        Assert.Equal("距离 (D3004)", dataSheet.Cell(1, 7).GetString());
        Assert.Equal("是", dataSheet.Cell(2, 10).GetString());
        Assert.Equal(50, dataSheet.Cell(2, 7).GetValue<int>());
        Assert.Equal(130.75, dataSheet.Cell(3, 11).GetValue<double>(), precision: 2);
        Assert.Equal(12.6, dataSheet.Cell(3, 15).GetValue<double>(), precision: 2);
        Assert.Equal(2, dataSheet.Cell(3, 2).GetValue<int>());

        var summarySheet = wb.Worksheet("测试概览");
        Assert.Equal("192.168.6.6:502", summarySheet.Cell(4, 2).GetString());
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
        Assert.NotNull(upgradedSession);
        Assert.Equal(1, upgradedSession.TargetCycleCount);
        Assert.Equal(1, upgradedSession.CompletedCycleCount);
        Assert.Single(upgradedSamples);
        Assert.Equal(1, upgradedSamples[0].CycleNumber);
        Assert.Equal(0, upgradedSamples[0].CycleElapsedMs);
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
