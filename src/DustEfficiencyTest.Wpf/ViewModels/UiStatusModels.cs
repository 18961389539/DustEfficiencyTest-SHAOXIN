using DustEfficiencyTest.Core.Models;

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

public sealed record EvaluationTrialItem(
    int Index,
    string SourceName,
    TestMode Mode,
    float DustAbilityPercent);
