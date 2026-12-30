using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Storage;
using DustEfficiencyTest.Data.Entities;
using DustEfficiencyTest.Data.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;

namespace DustEfficiencyTest.Data.Repositories;

public sealed class TestDataRepository : ITestDataRepository, IDataDirectoryProvider
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly LocalDataLayout _layout;

    public TestDataRepository(IDbContextFactory<AppDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
        using var db = contextFactory.CreateDbContext();
        var connectionString = db.Database.GetConnectionString() ?? string.Empty;
        var builder = new SqliteConnectionStringBuilder(connectionString);
        _layout = AppStoragePaths.ForDatabase(builder.DataSource);
    }

    public LocalDataLayout DataLayout => _layout;

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        _layout.EnsureDirectories();
        var restored = TryRestoreFromMarker();
        if (!restored)
        {
            DatabaseBackupService.BackupDatabase(
                _layout.DatabasePath,
                _layout.DatabaseBackupsDirectory,
                "startup");
        }

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await UpgradeLegacySchemaAsync(db, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AcquisitionSettings> GetOrCreateSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var config = await db.PlcConfigs.OrderBy(c => c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (config is null)
        {
            config = new PlcConfigEntity();
            db.PlcConfigs.Add(config);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return config.ToSettings();
    }

    public async Task SaveSettingsAsync(AcquisitionSettings settings, CancellationToken cancellationToken = default)
    {
        DatabaseBackupService.BackupDatabase(
            _layout.DatabasePath,
            _layout.DatabaseBackupsDirectory,
            "settings");

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var config = await db.PlcConfigs.OrderBy(c => c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (config is null)
        {
            config = new PlcConfigEntity();
            config.ApplyFrom(settings);
            db.PlcConfigs.Add(config);
        }
        else
        {
            config.ApplyFrom(settings);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        SettingsProfileService.Save(settings, _layout);
    }

    public async Task<TestSessionSummary> CreateSessionAsync(
        DateTime startTime,
        AcquisitionSettings settings,
        int targetCycleCount = 1,
        float dustWeight = 0,
        float binEmptyWeight = 0,
        float binAfterWeight = 0,
        ProgramInfoPositions? programInfo = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var effectiveProgramInfo = programInfo ?? ProgramInfoPositions.Empty;
        var entity = new TestSessionEntity
        {
            SessionName = $"能效测试_{startTime:yyyyMMdd_HHmmss}",
            StartTime = startTime,
            // 采样节奏固定为 20 ms（100 ms 表格网格由 20 ms 原始流插值而来），如实记录有效采样间隔。
            SampleIntervalMs = DustEfficiencyTest.Core.Services.DataAcquisitionService.FixedSampleIntervalMs,
            PlcIp = settings.IpAddress,
            PlcPort = settings.Port,
            TriggerAddress = settings.TriggerAddress,
            CycleCountAddress = settings.CycleCountAddress,
            TargetCycleCount = targetCycleCount,
            CompletedCycleCount = 0,
            DistanceAddress = settings.DistanceAddress,
            PressureAddress = settings.PressureAddress,
            VoltageAddress = settings.VoltageAddress,
            CurrentAddress = settings.CurrentAddress,
            PowerAddress = settings.PowerAddress,
            ScaleAddress = $"串口:{settings.ScalePortName}",
            StartPositionAddress = settings.StartPositionAddress,
            EndPositionAddress = settings.EndPositionAddress,
            PositionDecimalPlaces = settings.PositionDecimalPlaces,
            AshSpreadDecimalPlaces = settings.AshSpreadDecimalPlaces,
            AshPressDecimalPlaces = settings.AshPressDecimalPlaces,
            AshSpreadStartPosition = effectiveProgramInfo.AshSpreadStart,
            AshSpreadEndPosition = effectiveProgramInfo.AshSpreadEnd,
            AshPressStartPosition = effectiveProgramInfo.AshPressStart,
            AshPressEndPosition = effectiveProgramInfo.AshPressEnd,
            AshSpreadCount = effectiveProgramInfo.AshSpreadCount,
            AshPressCount = effectiveProgramInfo.AshPressCount,
            DustWeight = dustWeight,
            BinEmptyWeight = binEmptyWeight,
            BinAfterWeight = binAfterWeight,
            TestMode = settings.TestMode,
            BrushWidthMillimeters = settings.BrushWidthMillimeters,
            CreviceLengthMeters = settings.CreviceLengthMeters,
            SampleCount = 0
        };

        db.TestSessions.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return entity.ToSummary();
    }

    public async Task UpdateSessionWeightsAsync(
        int sessionId,
        float dustWeight,
        float binEmptyWeight,
        float binAfterWeight,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.TestSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        session.DustWeight = dustWeight;
        session.BinEmptyWeight = binEmptyWeight;
        session.BinAfterWeight = binAfterWeight;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteSessionAsync(
        int sessionId,
        DateTime endTime,
        int sampleCount,
        int completedCycleCount = 1,
        int targetCycleCount = 1,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.TestSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        session.EndTime = endTime;
        session.SampleCount = sampleCount;
        session.CompletedCycleCount = completedCycleCount;
        session.TargetCycleCount = targetCycleCount;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReopenSessionAsync(
        int sessionId,
        int targetCycleCount,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.TestSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        session.EndTime = null;
        session.TargetCycleCount = Math.Max(session.TargetCycleCount, targetCycleCount);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AddMeasurementBatchAsync(
        int sessionId,
        IReadOnlyList<MeasurementSample> samples,
        CancellationToken cancellationToken = default)
    {
        if (samples.Count == 0)
        {
            return;
        }

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        var entities = samples.Select(s => MeasurementPointEntity.FromSample(sessionId, s)).ToList();
        await db.MeasurementPoints.AddRangeAsync(entities, cancellationToken).ConfigureAwait(false);

        var session = await db.TestSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is not null)
        {
            session.SampleCount += entities.Count;
            db.Entry(session).Property(s => s.SampleCount).IsModified = true;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TestSessionSummary>> GetRecentSessionsAsync(
        int maxCount = 50,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.TestSessions
            .AsNoTracking()
            .OrderByDescending(s => s.StartTime)
            .Take(maxCount)
            .Select(s => s.ToSummary())
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<(TestSessionSummary? Session, IReadOnlyList<MeasurementSample> Samples)> GetSessionSamplesAsync(
        int sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.TestSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken)
            .ConfigureAwait(false);

        if (session is null)
        {
            return (null, Array.Empty<MeasurementSample>());
        }

        var points = await db.MeasurementPoints
            .AsNoTracking()
            .Where(p => p.TestSessionId == sessionId)
            .OrderBy(p => p.SampleIndex)
            .Select(p => p.ToSample())
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return (session.ToSummary(), points);
    }

    public async Task DeleteSessionAsync(int sessionId, CancellationToken cancellationToken = default)
    {
        DatabaseBackupService.BackupDatabase(
            _layout.DatabasePath,
            _layout.DatabaseBackupsDirectory,
            "delete-session");

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.TestSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is not null)
        {
            db.TestSessions.Remove(session);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private bool TryRestoreFromMarker()
    {
        var markerPath = Path.Combine(_layout.ConfigDirectory, "restore_database.db");
        if (!File.Exists(markerPath))
        {
            return false;
        }

        DatabaseBackupService.RestoreDatabase(
            markerPath,
            _layout.DatabasePath,
            _layout.DatabaseBackupsDirectory);

        var archivePath = LocalDataBackupManager.BuildBackupPath(
            markerPath,
            _layout.MigrationBackupsDirectory,
            "restored");
        File.Move(markerPath, archivePath, overwrite: false);
        return true;
    }

    public async Task AddReportExportAsync(ReportExportRecord record, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.ReportExports.Add(new ReportExportEntity
        {
            TestSessionId = record.TestSessionId,
            SessionName = record.SessionName,
            FilePath = record.FilePath,
            Format = record.Format,
            ExportedAt = record.ExportedAt,
            TestNumber = record.TestNumber
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpgradeLegacySchemaAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = db.Database.GetDbConnection();
            await EnsureColumnAsync(connection, "PlcConfigs", "CycleCountAddress", "TEXT NOT NULL DEFAULT 'D3000'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "CycleCountDataType", "INTEGER NOT NULL DEFAULT 3", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ScaleAddress", "TEXT NOT NULL DEFAULT 'D3014'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ScaleDataType", "INTEGER NOT NULL DEFAULT 4", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "StartPositionAddress", "TEXT NOT NULL DEFAULT 'D3016'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "StartPositionDataType", "INTEGER NOT NULL DEFAULT 2", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "EndPositionAddress", "TEXT NOT NULL DEFAULT 'D3018'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "EndPositionDataType", "INTEGER NOT NULL DEFAULT 2", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ForceDirectionAddress", "TEXT NOT NULL DEFAULT 'D3034'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ForceDirectionDataType", "INTEGER NOT NULL DEFAULT 2", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshSpreadStartAddress", "TEXT NOT NULL DEFAULT 'D100'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshSpreadStartDataType", "INTEGER NOT NULL DEFAULT 2", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshSpreadEndAddress", "TEXT NOT NULL DEFAULT 'D200'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshSpreadEndDataType", "INTEGER NOT NULL DEFAULT 2", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshPressStartAddress", "TEXT NOT NULL DEFAULT 'D400'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshPressStartDataType", "INTEGER NOT NULL DEFAULT 2", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshPressEndAddress", "TEXT NOT NULL DEFAULT 'D450'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshPressEndDataType", "INTEGER NOT NULL DEFAULT 2", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshSpreadCountAddress", "TEXT NOT NULL DEFAULT 'D250'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshSpreadCountDataType", "INTEGER NOT NULL DEFAULT 3", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshPressCountAddress", "TEXT NOT NULL DEFAULT 'D500'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshPressCountDataType", "INTEGER NOT NULL DEFAULT 3", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshSpreadDecimalPlaces", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "AshPressDecimalPlaces", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "PositionDecimalPlaces", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "PositionSpikeThresholdMm", "REAL NOT NULL DEFAULT 150", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "DustWeightAddress", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "DustWeightDataType", "INTEGER NOT NULL DEFAULT 4", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "BinEmptyWeightAddress", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "BinEmptyWeightDataType", "INTEGER NOT NULL DEFAULT 4", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "BinAfterWeightAddress", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "BinAfterWeightDataType", "INTEGER NOT NULL DEFAULT 4", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "TestMode", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "BrushWidthMillimeters", "REAL NOT NULL DEFAULT 280", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "CreviceLengthMeters", "REAL NOT NULL DEFAULT 1", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ScalePortName", "TEXT NOT NULL DEFAULT 'COM2'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ScaleBaudRate", "INTEGER NOT NULL DEFAULT 9600", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ScaleCaptureMilliseconds", "INTEGER NOT NULL DEFAULT 500", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportOutputDirectory", "TEXT NOT NULL DEFAULT 'Reports'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportTemplateFileName", "TEXT NOT NULL DEFAULT 'Report.xlsx'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "OpenReportAfterExport", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportCompanyNameChinese", "TEXT NOT NULL DEFAULT '苏州布拉捷有限公司'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportCompanyNameEnglish", "TEXT NOT NULL DEFAULT 'Suzhou BLG Co.,Ltd'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportProductNumber", "TEXT NOT NULL DEFAULT '—'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportProductName", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportOperator", "TEXT NOT NULL DEFAULT 'OP001'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportTestNumberChinese", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportTestNumberEnglish", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportDepartmentChinese", "TEXT NOT NULL DEFAULT '实验室'", cancellationToken);
            await EnsureColumnAsync(connection, "PlcConfigs", "ReportDepartmentEnglish", "TEXT NOT NULL DEFAULT 'Laboratory'", cancellationToken);

            var defaultReportOutputDirectory = ReportOutputDefaults.DefaultDirectory;
            if (!string.IsNullOrWhiteSpace(defaultReportOutputDirectory))
            {
                await using var migrateReportOutputCommand = connection.CreateCommand();
                migrateReportOutputCommand.CommandText = """
                    UPDATE "PlcConfigs"
                    SET "ReportOutputDirectory" = $defaultDirectory
                    WHERE "ReportOutputDirectory" IS NULL
                       OR LOWER(TRIM("ReportOutputDirectory")) IN ('', 'reports')
                    """;
                var defaultDirectoryParameter = migrateReportOutputCommand.CreateParameter();
                defaultDirectoryParameter.ParameterName = "$defaultDirectory";
                defaultDirectoryParameter.Value = defaultReportOutputDirectory;
                migrateReportOutputCommand.Parameters.Add(defaultDirectoryParameter);
                await migrateReportOutputCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await EnsureColumnAsync(connection, "TestSessions", "CycleCountAddress", "TEXT NOT NULL DEFAULT 'D3000'", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "TargetCycleCount", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "CompletedCycleCount", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "ScaleAddress", "TEXT NOT NULL DEFAULT 'D3014'", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "StartPositionAddress", "TEXT NOT NULL DEFAULT 'D3016'", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "EndPositionAddress", "TEXT NOT NULL DEFAULT 'D3018'", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "PositionDecimalPlaces", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "AshSpreadDecimalPlaces", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "AshPressDecimalPlaces", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "AshSpreadStartPosition", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "AshSpreadEndPosition", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "AshPressStartPosition", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "AshPressEndPosition", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "AshSpreadCount", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "AshPressCount", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "DustWeight", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "BinEmptyWeight", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "BinAfterWeight", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "TestMode", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "BrushWidthMillimeters", "REAL NOT NULL DEFAULT 280", cancellationToken);
            await EnsureColumnAsync(connection, "TestSessions", "CreviceLengthMeters", "REAL NOT NULL DEFAULT 1", cancellationToken);

            await EnsureColumnAsync(connection, "MeasurementPoints", "CycleNumber", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
            await EnsureColumnAsync(connection, "MeasurementPoints", "CycleElapsedMs", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "MeasurementPoints", "ScaleWeight", "REAL NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "MeasurementPoints", "StartPosition", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "MeasurementPoints", "EndPosition", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "MeasurementPoints", "ForceDirection", "INTEGER NOT NULL DEFAULT 0", cancellationToken);

            await using var migrateDefaultsCommand = connection.CreateCommand();
            migrateDefaultsCommand.CommandText = """
                UPDATE "PlcConfigs"
                SET "CycleCountAddress" = 'D3000',
                    "CycleCountDataType" = 3,
                    "TriggerAddress" = 'D3002',
                    "TriggerDataType" = 2,
                    "DistanceAddress" = 'D3004',
                    "DistanceDataType" = 2,
                    "PressureAddress" = 'D3006',
                    "PressureDataType" = 4,
                    "VoltageAddress" = 'D3008',
                    "VoltageDataType" = 4,
                    "CurrentAddress" = 'D3010',
                    "CurrentDataType" = 4,
                    "PowerAddress" = 'D3012',
                    "PowerDataType" = 4,
                    "ScaleAddress" = 'D3014',
                    "ScaleDataType" = 4,
                    "StartPositionAddress" = 'D3016',
                    "StartPositionDataType" = 2,
                    "EndPositionAddress" = 'D3018',
                    "EndPositionDataType" = 2
                WHERE "TriggerAddress" = 'D4'
                  AND "DistanceAddress" = 'D500'
                  AND "PressureAddress" = 'D400'
                """;
            await migrateDefaultsCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var createReportExportsCommand = connection.CreateCommand();
            createReportExportsCommand.CommandText = """
                CREATE TABLE IF NOT EXISTS "ReportExports" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_ReportExports" PRIMARY KEY AUTOINCREMENT,
                    "TestSessionId" INTEGER NOT NULL,
                    "SessionName" TEXT NOT NULL,
                    "FilePath" TEXT NOT NULL,
                    "Format" TEXT NOT NULL,
                    "ExportedAt" TEXT NOT NULL,
                    "TestNumber" TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_ReportExports_TestSessionId" ON "ReportExports" ("TestSessionId");
                """;
            await createReportExportsCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var backfillCommand = connection.CreateCommand();
            backfillCommand.CommandText = """
                UPDATE "TestSessions"
                SET "CompletedCycleCount" = 1
                WHERE "CompletedCycleCount" = 0 AND "EndTime" IS NOT NULL
                """;
            await backfillCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static async Task EnsureColumnAsync(
        DbConnection connection,
        string tableName,
        string columnName,
        string definition,
        CancellationToken cancellationToken)
    {
        await using var checkCommand = connection.CreateCommand();
        checkCommand.CommandText =
            $"SELECT COUNT(*) FROM pragma_table_info('{tableName}') WHERE name = '{columnName}'";
        var result = await checkCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (Convert.ToInt64(result) > 0)
        {
            return;
        }

        await using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{columnName}\" {definition}";
        await alterCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
