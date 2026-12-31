using System;
using System.IO;

namespace DustEfficiencyTest.Core.Storage;

/// <summary>
/// 运行时可变数据（数据库、JSON 配置、模板、备份）的目录布局。
/// 日志不在此列，仍保留在程序目录的 logs 下。
/// </summary>
public sealed record LocalDataLayout(string RootDirectory)
{
    public const string DatabaseFileName = "dust_efficiency_test.db";
    public const string SettingsProfileFileName = "settings_profile.json";
    public const string HistoryViewStateFileName = "history_view_state.json";

    public string DatabaseDirectory => Path.Combine(RootDirectory, "Database");
    public string DatabasePath => Path.Combine(DatabaseDirectory, DatabaseFileName);
    public string ConfigDirectory => Path.Combine(RootDirectory, "Config");
    public string SettingsProfilePath => Path.Combine(ConfigDirectory, SettingsProfileFileName);
    public string HistoryViewStatePath => Path.Combine(ConfigDirectory, HistoryViewStateFileName);
    public string TemplatesDirectory => Path.Combine(RootDirectory, "Templates");
    public string BackupsDirectory => Path.Combine(RootDirectory, "Backups");
    public string DatabaseBackupsDirectory => Path.Combine(BackupsDirectory, "Database");
    public string ConfigBackupsDirectory => Path.Combine(BackupsDirectory, "Config");
    public string MigrationBackupsDirectory => Path.Combine(BackupsDirectory, "Migration");

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(DatabaseDirectory);
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(TemplatesDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(DatabaseBackupsDirectory);
        Directory.CreateDirectory(ConfigBackupsDirectory);
        Directory.CreateDirectory(MigrationBackupsDirectory);
    }
}

/// <summary>
/// 数据目录提供者：仓储实现该接口，供界面层查询数据库/配置/备份的实际位置。
/// </summary>
public interface IDataDirectoryProvider
{
    LocalDataLayout DataLayout { get; }
}

/// <summary>
/// 默认数据根目录为 %LOCALAPPDATA%\DustEfficiencyTest。
/// 支持通过环境变量 DUST_EFFICIENCY_TEST_DATA_DIR 覆盖（便于测试或便携部署）。
/// 当仓储使用非默认数据库路径（如单元测试的临时库）时，数据布局退化为该数据库所在目录，
/// 避免测试污染真实用户数据目录。
/// </summary>
public static class AppStoragePaths
{
    public const string DataDirectoryOverrideEnvironmentVariable = "DUST_EFFICIENCY_TEST_DATA_DIR";
    public const string ApplicationFolderName = "DustEfficiencyTest";

    public static LocalDataLayout Default => new(ResolveRootDirectory());

    public static LocalDataLayout ForDatabase(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("数据库路径不能为空。", nameof(databasePath));
        }

        var fullPath = Path.GetFullPath(databasePath);
        var defaultLayout = Default;
        if (string.Equals(fullPath, Path.GetFullPath(defaultLayout.DatabasePath), StringComparison.OrdinalIgnoreCase))
        {
            return defaultLayout;
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException($"无法确定数据库所在目录：{databasePath}");
        }

        // 兼容 <root>/Database/<db> 的布局，使自定义数据根目录与默认布局保持一致
        if (string.Equals(Path.GetFileName(directory), "Database", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(fullPath), LocalDataLayout.DatabaseFileName, StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(directory);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                directory = parent;
            }
        }

        return new LocalDataLayout(directory);
    }

    private static string ResolveRootDirectory()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable(DataDirectoryOverrideEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            return Path.GetFullPath(overrideDirectory);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            throw new InvalidOperationException(
                "无法确定当前用户的 LocalAppData 目录；请设置环境变量 " +
                $"{DataDirectoryOverrideEnvironmentVariable} 指定数据目录。");
        }

        return Path.Combine(localAppData, ApplicationFolderName);
    }
}
