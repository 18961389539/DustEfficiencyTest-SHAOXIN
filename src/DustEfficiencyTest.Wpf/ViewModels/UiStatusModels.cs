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

public enum SettingsErrorSection
{
    Communication,
    PlcAddress,
    ScaleAndReport,
    ReportInfo
}

public sealed record SettingsValidationErrorInfo(
    string Message,
    SettingsErrorSection Section,
    string TargetKey,
    AddressChannelViewModel? Channel = null);

public sealed record EvaluationTrialItem(
    int Index,
    string SourceName,
    TestMode Mode,
    float DustAbilityPercent);
