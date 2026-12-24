namespace DustEfficiencyTest.Core.Models;

/// <summary>
/// 报表与导出文件的默认输出目录：当前用户的桌面目录；无法获取桌面路径时回退到程序目录下的 Reports。
/// </summary>
public static class ReportOutputDefaults
{
    /// <summary>旧版本默认的报表输出目录（相对程序目录），仅用于升级时迁移旧配置。</summary>
    public const string LegacyDefaultDirectory = "Reports";

    /// <summary>无法获取桌面目录时使用的回退目录。</summary>
    public const string FallbackDirectory = "Reports";

    public static string DefaultDirectory
    {
        get
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            return string.IsNullOrWhiteSpace(desktop) ? FallbackDirectory : desktop;
        }
    }
}
