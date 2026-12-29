using System.Text;

namespace DustEfficiencyTest.Core.Storage;

/// <summary>
/// 运行日志落盘：写入程序目录下 <c>logs/app-yyyyMMdd.log</c>，供事后追溯采集、周期切换、导出等过程。
/// 写入失败不抛出异常，避免影响主流程。
/// </summary>
public static class AppFileLog
{
    private static readonly object Sync = new();
    private static string? _directoryOverride;

    public static string DirectoryPath =>
        _directoryOverride ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");

    public static string CurrentLogFilePath =>
        Path.Combine(DirectoryPath, $"app-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>仅供测试指定日志目录。</summary>
    public static void SetDirectoryForTests(string? directory) => _directoryOverride = directory;

    public static void Info(string category, string message) => Write("INFO", category, message);

    public static void Warning(string category, string message) => Write("WARN", category, message);

    public static void Error(string category, string message, Exception? exception = null) =>
        Write("ERROR", category, exception is null
            ? message
            : $"{message} | {exception.GetType().Name}: {exception.Message}");

    private static void Write(string level, string category, string message)
    {
        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {message}{Environment.NewLine}";
            lock (Sync)
            {
                Directory.CreateDirectory(DirectoryPath);
                File.AppendAllText(CurrentLogFilePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败不影响采集与报表主流程。
        }
    }
}
