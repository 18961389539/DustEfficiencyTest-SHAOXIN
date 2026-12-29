using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Storage;

/// <summary>
/// 设置配置 JSON 的序列化与落盘：每次覆盖前自动备份旧文件，并原子写入新文件。
/// </summary>
public static class SettingsProfileService
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize(AcquisitionSettings settings) =>
        JsonSerializer.Serialize(settings, JsonOptions);

    public static AcquisitionSettings Deserialize(string json) =>
        JsonSerializer.Deserialize<AcquisitionSettings>(json, JsonOptions)
        ?? throw new InvalidDataException("配置文件为空或格式无法识别。");

    /// <summary>将当前设置写入本地数据目录中的 settings_profile.json，并备份旧版本。</summary>
    public static string Save(AcquisitionSettings settings, LocalDataLayout layout)
    {
        layout.EnsureDirectories();
        if (File.Exists(layout.SettingsProfilePath))
        {
            LocalDataBackupManager.BackupFile(
                layout.SettingsProfilePath,
                layout.ConfigBackupsDirectory,
                "before-save");
        }

        LocalDataBackupManager.WriteJsonAtomically(layout.SettingsProfilePath, Serialize(settings));
        return layout.SettingsProfilePath;
    }

    /// <summary>覆盖用户指定的 JSON 配置文件前，先在本地备份目录中留档。</summary>
    public static string? BackupBeforeOverwrite(string? filePath, LocalDataLayout layout) =>
        LocalDataBackupManager.BackupFile(filePath, layout.ConfigBackupsDirectory, "before-overwrite");
}
