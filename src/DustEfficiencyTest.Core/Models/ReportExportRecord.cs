namespace DustEfficiencyTest.Core.Models;

/// <summary>报表导出记录：把导出文件与测试会话绑定，便于从报表反查库内数据。</summary>
public sealed record ReportExportRecord(
    int TestSessionId,
    string SessionName,
    string FilePath,
    string Format,
    DateTime ExportedAt,
    string TestNumber);
