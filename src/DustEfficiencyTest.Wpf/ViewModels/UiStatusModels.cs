namespace DustEfficiencyTest.Wpf.ViewModels;

public enum UiMessageSeverity
{
    Info,
    Warning,
    Error
}

public sealed record ActivityLogEntry(
    DateTime Timestamp,
    UiMessageSeverity Severity,
    string Message);
