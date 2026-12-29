using System.IO;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Storage;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Entities;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Data.Storage;
using Microsoft.EntityFrameworkCore;

namespace DustEfficiencyTest.Tests;

public sealed class LocalDataStorageTests : IDisposable
{
    private readonly string _tempDir;

    public LocalDataStorageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"DustEffStorage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void AppStoragePaths_Default_UsesLocalAppDataAndHonorsOverride()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable(AppStoragePaths.DataDirectoryOverrideEnvironmentVariable);
        var expectedRoot = string.IsNullOrWhiteSpace(overrideDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppStoragePaths.ApplicationFolderName)
            : Path.GetFullPath(overrideDirectory);
        Assert.Equal(expectedRoot, AppStoragePaths.Default.RootDirectory);
        Assert.EndsWith(Path.Combine("Database", "dust_efficiency_test.db"), AppStoragePaths.Default.DatabasePath);
    }

    [Fact]
    public void Migration_MovesLegacyDatabaseConfigAndTemplate_WithoutDeletingOriginals()
    {
        var legacyDir = Path.Combine(_tempDir, "legacy_app");
        var target = new LocalDataLayout(Path.Combine(_tempDir, "local_appdata"));
        Directory.CreateDirectory(legacyDir);
        target.EnsureDirectories();

        var legacyDb = Path.Combine(legacyDir, LocalDataLayout.DatabaseFileName);
        CreateDatabaseWithSettings(legacyDb, "10.0.0.1");
        var legacyJson = Path.Combine(legacyDir, "DustEfficiencyTest_settings.json");
        File.WriteAllText(legacyJson, "{\"ProfileVersion\": 1}");
        var legacyTemplate = Path.Combine(legacyDir, "Report.xlsx");
        File.WriteAllText(legacyTemplate, "template");
        var runtimeConfig = Path.Combine(legacyDir, "DustEfficiencyTest.Wpf.deps.json");
        File.WriteAllText(runtimeConfig, "{}");

        LocalDataMigration.MigrateLegacyData(legacyDir, target);

        Assert.True(File.Exists(target.DatabasePath));
        Assert.Equal("10.0.0.1", ReadConfiguredIp(target.DatabasePath));
        Assert.True(File.Exists(Path.Combine(target.ConfigDirectory, "DustEfficiencyTest_settings.json")));
        Assert.True(File.Exists(Path.Combine(target.TemplatesDirectory, "Report.xlsx")));
        Assert.True(File.Exists(runtimeConfig));

        Assert.False(File.Exists(legacyDb));
        Assert.False(File.Exists(legacyJson));
        Assert.False(File.Exists(legacyTemplate));
        Assert.NotEmpty(Directory.GetFiles(target.MigrationBackupsDirectory));
    }

    [Fact]
    public async Task Migration_PrefersLegacyDatabaseWithSessionHistory_OverEmptyNewDatabase()
    {
        var legacyDir = Path.Combine(_tempDir, "legacy_history_app");
        var target = new LocalDataLayout(Path.Combine(_tempDir, "history_local_appdata"));
        Directory.CreateDirectory(legacyDir);
        target.EnsureDirectories();

        var legacyDb = Path.Combine(legacyDir, LocalDataLayout.DatabaseFileName);
        var legacyRepo = new TestDataRepository(new TestDbContextFactory(legacyDb));
        await legacyRepo.EnsureInitializedAsync();
        var legacySettings = await legacyRepo.GetOrCreateSettingsAsync();
        legacySettings.IpAddress = "192.168.6.6";
        await legacyRepo.SaveSettingsAsync(legacySettings);
        await legacyRepo.CreateSessionAsync(DateTime.UtcNow, legacySettings);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var factory = new TestDbContextFactory(target.DatabasePath);
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        // 让空的目标库看起来比含历史数据的旧库更新
        File.SetLastWriteTimeUtc(legacyDb, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(target.DatabasePath, DateTime.UtcNow);

        var legacyCount = CountSessions(legacyDb);
        Assert.Equal(1, legacyCount);
        Assert.Equal(0, CountSessions(target.DatabasePath));

        LocalDataMigration.MigrateLegacyData(legacyDir, target);

        using (var verify = factory.CreateDbContext())
        {
            Assert.Equal(1, verify.TestSessions.Count());
            Assert.Equal("192.168.6.6", verify.PlcConfigs.Single().IpAddress);
        }
    }

    [Fact]
    public void BackupFile_CreatesTimestampedCopies_AndPrunesOldBackups()
    {
        var source = Path.Combine(_tempDir, "sample.json");
        var backups = Path.Combine(_tempDir, "backups");
        File.WriteAllText(source, "{}");

        for (var i = 0; i < 5; i++)
        {
            File.WriteAllText(source, $"{{\"value\":{i}}}");
            var backup = LocalDataBackupManager.BackupFile(source, backups, "test", maxBackups: 3);
            Assert.NotNull(backup);
            Assert.Contains("_test.json", backup, StringComparison.Ordinal);
        }

        var files = Directory.GetFiles(backups);
        Assert.Equal(3, files.Length);
        Assert.Contains(files, path => File.ReadAllText(path) == "{\"value\":4}");
    }

    [Fact]
    public async Task Repository_SavesDatabaseAndJsonProfile_WithAutomaticBackups()
    {
        var layout = new LocalDataLayout(Path.Combine(_tempDir, "data"));
        var dbPath = layout.DatabasePath;
        var factory = new TestDbContextFactory(dbPath);
        var repo = new TestDataRepository(factory);

        await repo.EnsureInitializedAsync();
        var settings = await repo.GetOrCreateSettingsAsync();
        settings.IpAddress = "192.168.1.10";
        await repo.SaveSettingsAsync(settings);

        Assert.True(File.Exists(layout.SettingsProfilePath));
        Assert.Contains("192.168.1.10", File.ReadAllText(layout.SettingsProfilePath));
        Assert.NotEmpty(Directory.GetFiles(layout.DatabaseBackupsDirectory, "*settings*.db"));

        settings.IpAddress = "192.168.1.20";
        await repo.SaveSettingsAsync(settings);
        Assert.Contains(
            Directory.GetFiles(layout.ConfigBackupsDirectory),
            path => File.ReadAllText(path).Contains("192.168.1.10", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Repository_RestoresDatabaseFromMarkerFile()
    {
        var layout = new LocalDataLayout(Path.Combine(_tempDir, "restore_data"));
        var factory = new TestDbContextFactory(layout.DatabasePath);
        var repo = new TestDataRepository(factory);

        await repo.EnsureInitializedAsync();
        var settings = await repo.GetOrCreateSettingsAsync();
        settings.IpAddress = "192.168.9.9";
        await repo.SaveSettingsAsync(settings);
        settings.IpAddress = "192.168.7.7";
        await repo.SaveSettingsAsync(settings);

        // 第二次保存前的备份中包含 192.168.9.9
        var backup = Directory.GetFiles(layout.DatabaseBackupsDirectory)
            .Where(path => Path.GetFileName(path).Contains("settings", StringComparison.Ordinal))
            .OrderBy(File.GetLastWriteTimeUtc)
            .Last();

        settings.IpAddress = "192.168.8.8";
        await repo.SaveSettingsAsync(settings);
        Assert.Equal("192.168.8.8", (await repo.GetOrCreateSettingsAsync()).IpAddress);

        File.Copy(backup, Path.Combine(layout.ConfigDirectory, "restore_database.db"));
        await repo.EnsureInitializedAsync();

        Assert.Equal("192.168.9.9", (await repo.GetOrCreateSettingsAsync()).IpAddress);
        Assert.False(File.Exists(Path.Combine(layout.ConfigDirectory, "restore_database.db")));
        Assert.Contains(
            Directory.GetFiles(layout.DatabaseBackupsDirectory),
            path => Path.GetFileName(path).Contains("before-restore", StringComparison.Ordinal));
    }

    private static int CountSessions(string databasePath)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM \"TestSessions\"";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static void CreateDatabaseWithSettings(string dbPath, string ipAddress)
    {
        var factory = new TestDbContextFactory(dbPath);
        using var db = factory.CreateDbContext();
        db.Database.EnsureCreated();
        var settings = new AcquisitionSettings { IpAddress = ipAddress };
        var entity = new PlcConfigEntity();
        entity.ApplyFrom(settings);
        db.PlcConfigs.Add(entity);
        db.SaveChanges();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private static string ReadConfiguredIp(string dbPath)
    {
        var factory = new TestDbContextFactory(dbPath);
        using var db = factory.CreateDbContext();
        return db.PlcConfigs.Single().IpAddress;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class TestDbContextFactory(string dbPath) : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;

        public AppDbContext CreateDbContext() => new(_options);
    }
}
