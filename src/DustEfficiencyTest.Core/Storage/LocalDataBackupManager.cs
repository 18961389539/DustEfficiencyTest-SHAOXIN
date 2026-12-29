using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DustEfficiencyTest.Core.Storage;

/// <summary>
/// 通用文件备份与轮转：带时间戳命名，按数量与保留天数自动清理旧备份。
/// </summary>
public static class LocalDataBackupManager
{
    public const int MaxBackupsPerCategory = 20;
    public static readonly TimeSpan MaxBackupAge = TimeSpan.FromDays(30);

    /// <summary>创建备份文件，返回备份完整路径；源文件不存在时返回 null。</summary>
    public static string? BackupFile(
        string? sourcePath,
        string backupDirectory,
        string? suffix = null,
        int maxBackups = MaxBackupsPerCategory,
        TimeSpan? maxAge = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return null;
        }

        var backupPath = BuildBackupPath(sourcePath, backupDirectory, suffix);
        try
        {
            File.Copy(sourcePath, backupPath, overwrite: false);
            // File.Copy 会保留源文件的修改时间，这里重置为备份创建时间，避免按保留天数清理时误删。
            File.SetLastWriteTimeUtc(backupPath, DateTime.UtcNow);
            PruneBackups(backupDirectory, maxBackups, maxAge);
            return backupPath;
        }
        catch
        {
            TryDelete(backupPath);
            throw;
        }
    }

    /// <summary>为 SQLite 在线备份等场景生成唯一的备份目标路径。</summary>
    public static string BuildBackupPath(string sourcePath, string backupDirectory, string? suffix = null)
    {
        Directory.CreateDirectory(backupDirectory);
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        var extension = Path.GetExtension(sourcePath);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        var safeSuffix = string.IsNullOrWhiteSpace(suffix) ? string.Empty : "_" + SanitizeSuffix(suffix);
        var candidate = Path.Combine(backupDirectory, $"{name}_{stamp}{safeSuffix}{extension}");
        if (File.Exists(candidate))
        {
            candidate = Path.Combine(
                backupDirectory,
                $"{name}_{stamp}{safeSuffix}_{Guid.NewGuid():N}{extension}");
        }

        return candidate;
    }

    /// <summary>写入文本配置时先写临时文件再原子替换，避免中途失败留下损坏的 JSON。</summary>
    public static void WriteJsonAtomically(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>按修改时间与数量上限清理备份目录中的备份文件。</summary>
    public static void PruneBackups(
        string backupDirectory,
        int maxBackups = MaxBackupsPerCategory,
        TimeSpan? maxAge = null)
    {
        if (!Directory.Exists(backupDirectory))
        {
            return;
        }

        var cutoff = DateTime.UtcNow - (maxAge ?? MaxBackupAge);
        var files = Directory.GetFiles(backupDirectory)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .ToList();

        foreach (var file in files.Skip(Math.Max(0, maxBackups)))
        {
            TryDelete(file.FullName);
        }

        foreach (var file in files.Where(info => info.LastWriteTimeUtc < cutoff))
        {
            TryDelete(file.FullName);
        }
    }

    private static string SanitizeSuffix(string suffix)
    {
        var chars = suffix
            .Where(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
            .Take(32)
            .ToArray();
        return new string(chars);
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
            // 备份清理失败不应影响主流程
        }
        catch (UnauthorizedAccessException)
        {
            // 备份清理失败不应影响主流程
        }
    }
}
