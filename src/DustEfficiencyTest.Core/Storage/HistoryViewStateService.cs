using System;
using System.IO;
using System.Text.Json;

namespace DustEfficiencyTest.Core.Storage;

/// <summary>
/// 历史数据页面的筛选、排序与采样视图偏好快照。
/// </summary>
public sealed record HistoryViewState
{
    public string SearchText { get; init; } = string.Empty;
    public string PlcSearchText { get; init; } = string.Empty;
    public string SelectedDateFilter { get; init; } = "全部日期";
    public string SelectedModeFilter { get; init; } = "全部模式";
    public string SelectedSortOrder { get; init; } = "最新优先";
    public DateTime? CustomStartDate { get; init; }
    public DateTime? CustomEndDate { get; init; }
    public string MinDustAbilityText { get; init; } = string.Empty;
    public string MaxDustAbilityText { get; init; } = string.Empty;
    public bool OnlyWithSamples { get; init; }
    public bool OnlyOutliers { get; init; }
    public bool OnlyInRangeSamples { get; init; }
    public int? SelectedSampleCycle { get; init; }
    public int SamplePageSize { get; init; } = 500;
    public string SelectedSampleMetric { get; init; } = "电子秤 (g)";

    public static HistoryViewState Default { get; } = new();
}

/// <summary>
/// 历史数据页面视图状态的本地持久化：写入数据目录 Config/history_view_state.json，
/// 采用原子替换避免损坏，文件缺失或格式异常时回退到默认状态。
/// </summary>
public sealed class HistoryViewStateService
{
    private readonly LocalDataLayout _layout;

    public HistoryViewStateService(LocalDataLayout? layout = null)
    {
        _layout = layout ?? AppStoragePaths.Default;
    }

    public string StateFilePath => _layout.HistoryViewStatePath;

    public HistoryViewState Load()
    {
        try
        {
            if (!File.Exists(StateFilePath))
            {
                return HistoryViewState.Default;
            }

            var json = File.ReadAllText(StateFilePath);
            return JsonSerializer.Deserialize<HistoryViewState>(json, SettingsProfileService.JsonOptions)
                ?? HistoryViewState.Default;
        }
        catch (JsonException)
        {
            return HistoryViewState.Default;
        }
        catch (IOException)
        {
            return HistoryViewState.Default;
        }
        catch (UnauthorizedAccessException)
        {
            return HistoryViewState.Default;
        }
    }

    public void Save(HistoryViewState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        try
        {
            var json = JsonSerializer.Serialize(state, SettingsProfileService.JsonOptions);
            LocalDataBackupManager.WriteJsonAtomically(StateFilePath, json);
        }
        catch (IOException)
        {
            // 视图状态仅为偏好设置，持久化失败不应影响历史数据页面正常使用
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }
}
