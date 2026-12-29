using System;
using System.IO;
using DustEfficiencyTest.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DustEfficiencyTest.Data.Storage;

/// <summary>
/// 使用 SQLite 的 VACUUM INTO 生成一致性数据库备份，避免直接拷贝文件时把 WAL 中未回落的内容漏掉。
/// </summary>
public static class DatabaseBackupService
{
    public static string? BackupDatabase(
        string databasePath,
        string backupDirectory,
        string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
        {
            return null;
        }

        var backupPath = LocalDataBackupManager.BuildBackupPath(databasePath, backupDirectory, reason);
        try
        {
            using var source = new SqliteConnection($"Data Source={databasePath}");
            source.Open();
            using var command = source.CreateCommand();
            command.CommandText = "VACUUM INTO $target;";
            command.Parameters.AddWithValue("$target", backupPath);
            command.ExecuteNonQuery();

            if (new FileInfo(backupPath).Length == 0)
            {
                throw new IOException("SQLite 备份生成了空文件。");
            }

            File.SetLastWriteTimeUtc(backupPath, DateTime.UtcNow);
            LocalDataBackupManager.PruneBackups(backupDirectory);
            return backupPath;
        }
        catch
        {
            TryDelete(backupPath);
            TryDelete(backupPath + "-wal");
            TryDelete(backupPath + "-shm");
            throw;
        }
    }

    /// <summary>将源数据库以一致状态复制到指定路径（不含 WAL/SHM 边车文件）。</summary>
    public static void CopyDatabaseTo(string sourceDatabasePath, string destinationDatabasePath)
    {
        var destinationDirectory = Path.GetDirectoryName(destinationDatabasePath);
        if (!string.IsNullOrWhiteSpace(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        var tempPath = destinationDatabasePath + ".copy_" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = new SqliteConnection($"Data Source={sourceDatabasePath}"))
            {
                source.Open();
                using var command = source.CreateCommand();
                command.CommandText = "VACUUM INTO $target;";
                command.Parameters.AddWithValue("$target", tempPath);
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();
            TryDelete(destinationDatabasePath + "-wal");
            TryDelete(destinationDatabasePath + "-shm");
            TryDelete(destinationDatabasePath);
            File.Move(tempPath, destinationDatabasePath, overwrite: true);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>
    /// 从备份恢复数据库；恢复前会先备份当前数据库。仅在程序启动时（无活动连接）调用。
    /// </summary>
    public static string RestoreDatabase(string backupPath, string databasePath, string backupDirectory)
    {
        if (!File.Exists(backupPath))
        {
            throw new FileNotFoundException("未找到用于恢复的数据库备份。", backupPath);
        }

        BackupDatabase(databasePath, backupDirectory, "before-restore");

        var destinationDirectory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        var tempPath = databasePath + ".restore_" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = new SqliteConnection($"Data Source={backupPath}"))
            {
                source.Open();
                using var command = source.CreateCommand();
                command.CommandText = "VACUUM INTO $target;";
                command.Parameters.AddWithValue("$target", tempPath);
                command.ExecuteNonQuery();
            }

            // 释放本进程内可能残留的 SQLite 连接池句柄，确保替换目标文件时不被占用
            SqliteConnection.ClearAllPools();
            TryDelete(databasePath + "-wal");
            TryDelete(databasePath + "-shm");
            TryDelete(databasePath);
            File.Move(tempPath, databasePath, overwrite: true);
            return databasePath;
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
