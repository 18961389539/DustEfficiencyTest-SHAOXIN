using System;
using System.IO;
using System.Linq;
using DustEfficiencyTest.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DustEfficiencyTest.Data.Storage;

/// <summary>
/// 将旧版本遗留在程序目录中的数据库、JSON 配置与模板迁移到 LOCALAPPDATA 数据目录。
/// 原文件只做移动归档（保留在 Backups/Migration 中），不会删除，确保升级可逆。
/// </summary>
public static class LocalDataMigration
{
    private static readonly string[] KnownConfigFileNames =
    [
        "DustEfficiencyTest_settings.json",
        "dust_efficiency_test_settings.json",
        "settings_profile.json",
        "appsettings.json"
    ];

    private static readonly string[] ExcludedJsonSuffixes =
    [
        ".deps.json",
        ".runtimeconfig.json",
        ".dev.runtimeconfig.json"
    ];

    public static void MigrateLegacyData(string legacyDirectory, LocalDataLayout? target = null)
    {
        if (string.IsNullOrWhiteSpace(legacyDirectory) || !Directory.Exists(legacyDirectory))
        {
            return;
        }

        target ??= AppStoragePaths.Default;
        target.EnsureDirectories();

        MigrateDatabase(legacyDirectory, target);
        MigrateConfigFiles(legacyDirectory, target);
        MigrateTemplates(legacyDirectory, target);
    }

    private static void MigrateDatabase(string legacyDirectory, LocalDataLayout target)
    {
        var legacyDb = Path.Combine(legacyDirectory, LocalDataLayout.DatabaseFileName);
        if (!File.Exists(legacyDb))
        {
            return;
        }

        var sidecars = new[] { legacyDb + "-wal", legacyDb + "-shm" }
            .Where(File.Exists)
            .ToArray();

        var shouldUseLegacy = !File.Exists(target.DatabasePath)
            || File.GetLastWriteTimeUtc(legacyDb) > File.GetLastWriteTimeUtc(target.DatabasePath)
            || (!HasSessionData(target.DatabasePath) && HasSessionData(legacyDb));

        if (shouldUseLegacy)
        {
            if (File.Exists(target.DatabasePath))
            {
                LocalDataBackupManager.BackupFile(
                    target.DatabasePath,
                    target.DatabaseBackupsDirectory,
                    "before-migration");
            }

            // 用 VACUUM INTO 生成一致的目标库，避免直接复制 WAL/SHM 边车造成损坏或文件占用
            DatabaseBackupService.CopyDatabaseTo(legacyDb, target.DatabasePath);
        }

        ArchiveFile(legacyDb, target.MigrationBackupsDirectory, "legacy");
        foreach (var sidecar in sidecars)
        {
            ArchiveFile(sidecar, target.MigrationBackupsDirectory, "legacy");
        }
    }

    private static void MigrateConfigFiles(string legacyDirectory, LocalDataLayout target)
    {
        var candidates = Directory.GetFiles(legacyDirectory, "*.json")
            .Where(path => KnownConfigFileNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                || (!ExcludedJsonSuffixes.Any(suffix =>
                        path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    && LooksLikeSettingsProfile(path)))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);

        foreach (var source in candidates)
        {
            var fileName = Path.GetFileName(source);
            var destination = Path.Combine(target.ConfigDirectory, fileName);
            if (IsSameFile(source, destination))
            {
                continue;
            }

            if (File.Exists(destination))
            {
                ArchiveFile(source, target.MigrationBackupsDirectory, "legacy-config");
            }
            else
            {
                MoveFile(source, destination);
            }
        }
    }

    private static void MigrateTemplates(string legacyDirectory, LocalDataLayout target)
    {
        var sources = Directory.GetFiles(legacyDirectory, "*.xlsx")
            .Concat(Directory.Exists(Path.Combine(legacyDirectory, "Templates"))
                ? Directory.GetFiles(Path.Combine(legacyDirectory, "Templates"), "*.xlsx")
                : []);

        foreach (var source in sources)
        {
            var destination = Path.Combine(target.TemplatesDirectory, Path.GetFileName(source));
            if (IsSameFile(source, destination))
            {
                continue;
            }

            if (File.Exists(destination))
            {
                ArchiveFile(source, target.MigrationBackupsDirectory, "legacy-template");
            }
            else
            {
                MoveFile(source, destination);
            }
        }
    }

    private static bool HasSessionData(string databasePath)
    {
        try
        {
            using var connection = new SqliteConnection($"Data Source={databasePath}");
            connection.Open();
            using var tableCommand = connection.CreateCommand();
            tableCommand.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'TestSessions'";
            if (Convert.ToInt64(tableCommand.ExecuteScalar()) == 0)
            {
                return false;
            }

            using var countCommand = connection.CreateCommand();
            countCommand.CommandText = "SELECT COUNT(*) FROM \"TestSessions\"";
            return Convert.ToInt64(countCommand.ExecuteScalar()) > 0;
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool LooksLikeSettingsProfile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new char[4096];
            using var reader = new StreamReader(stream);
            var read = reader.Read(buffer, 0, buffer.Length);
            return new string(buffer, 0, read).Contains("\"ProfileVersion\"", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ArchiveFile(string source, string archiveDirectory, string suffix)
    {
        var destination = LocalDataBackupManager.BuildBackupPath(source, archiveDirectory, suffix);
        MoveFile(source, destination);
    }

    private static void MoveFile(string source, string destination)
    {
        try
        {
            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Move(source, destination, overwrite: false);
        }
        catch (IOException)
        {
            // 文件被占用或目标已存在时保留原文件，绝不删除用户数据
        }
        catch (UnauthorizedAccessException)
        {
            // 无权限时保留原文件
        }
    }

    private static bool IsSameFile(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
}
