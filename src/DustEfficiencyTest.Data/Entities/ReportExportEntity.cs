namespace DustEfficiencyTest.Data.Entities;

public sealed class ReportExportEntity
{
    public int Id { get; set; }
    public int TestSessionId { get; set; }
    public string SessionName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public DateTime ExportedAt { get; set; }
    public string TestNumber { get; set; } = string.Empty;
}
