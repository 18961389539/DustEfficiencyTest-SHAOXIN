using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

public sealed record MultiTrialEvaluationResult(
    TestMode Mode,
    int TrialCount,
    int RequiredTrialCount,
    bool IsComplete,
    bool RequiresAdditionalTrials,
    double AverageAbilityPercent,
    double SpreadPercent,
    double? AllowedSpreadPercent,
    string SummaryText);

/// <summary>
/// 按 GB/T 38048.2-2021（IDT IEC 62885-2:2016）判定多轮试验除尘能力：
/// 5.1.6 硬地板 KB(3)/KB(5)、5.2.3 带缝隙硬地板 Kcr(2)、5.3.7 地毯 KT(3)/KT(5)。
/// </summary>
public static class StandardMultiTrialEvaluator
{
    /// <summary>5.1.6 / 5.3.7：3 次结果的极差超过 3 个百分点时，追加 2 次试验取 5 次均值。</summary>
    public const double AllowedSpreadPercent = 3.0d;

    private const string StandardName = "GB/T 38048.2-2021";

    public static MultiTrialEvaluationResult Evaluate(
        TestMode mode,
        IReadOnlyList<double> trialAbilities)
    {
        ArgumentNullException.ThrowIfNull(trialAbilities);

        return mode switch
        {
            TestMode.HardFloor => EvaluateThreePlusTwo(
                mode, trialAbilities, "5.1.6", "KB(3)", "KB(5)", "次试验"),
            TestMode.FloorCrevice => EvaluateCrevice(trialAbilities),
            _ => EvaluateThreePlusTwo(
                mode, trialAbilities, "5.3.7", "KT(3)", "KT(5)", "个清洁周期")
        };
    }

    private static MultiTrialEvaluationResult EvaluateThreePlusTwo(
        TestMode mode,
        IReadOnlyList<double> trialAbilities,
        string clause,
        string label3,
        string label5,
        string trialUnit)
    {
        var count = trialAbilities.Count;
        if (count < 3)
        {
            var currentAvg = count > 0 ? Math.Round(trialAbilities.Average(), 2) : 0d;
            var currentSpread = count > 1
                ? Math.Round(trialAbilities.Max() - trialAbilities.Min(), 2)
                : 0d;
            var initialSummary = count == 0
                ? $"尚未计入试验数据，请至少添加 3 {trialUnit}（{StandardName} {clause}）。"
                : $"已计入 {count}/3 {trialUnit}（当前均值 {currentAvg:F2}%），按 {StandardName} {clause} 尚需 {3 - count} {trialUnit}。";

            return new MultiTrialEvaluationResult(
                Mode: mode,
                TrialCount: count,
                RequiredTrialCount: 3,
                IsComplete: false,
                RequiresAdditionalTrials: false,
                AverageAbilityPercent: currentAvg,
                SpreadPercent: currentSpread,
                AllowedSpreadPercent: null,
                SummaryText: initialSummary);
        }

        var firstThree = trialAbilities.Take(3).ToArray();
        var mean3 = firstThree.Average();
        var spread3Raw = firstThree.Max() - firstThree.Min();
        var spread3 = Math.Round(spread3Raw, 2);
        var needsAdditional = spread3Raw > AllowedSpreadPercent;

        if (needsAdditional && count < 5)
        {
            return new MultiTrialEvaluationResult(
                Mode: mode,
                TrialCount: count,
                RequiredTrialCount: 5,
                IsComplete: false,
                RequiresAdditionalTrials: true,
                AverageAbilityPercent: Math.Round(mean3, 2),
                SpreadPercent: spread3,
                AllowedSpreadPercent: AllowedSpreadPercent,
                SummaryText: $"前 3 {trialUnit}均值 {mean3:F2}%，极差 {spread3:F2}% > {AllowedSpreadPercent:F2}%，按 {StandardName} {clause} 需追加 {5 - count} {trialUnit}取 5 次均值 {label5}。");
        }

        var usedTrials = needsAdditional ? trialAbilities.Take(5).ToArray() : firstThree;
        var finalAvg = Math.Round(usedTrials.Average(), 2);
        var finalSpread = Math.Round(usedTrials.Max() - usedTrials.Min(), 2);
        var label = needsAdditional ? label5 : label3;
        var detail = needsAdditional
            ? $"前 3 {trialUnit}极差 {spread3:F2}% > {AllowedSpreadPercent:F2}%，按 {StandardName} {clause} 完成 5 次试验：{label} = {finalAvg:F2}%（5 次极差 {finalSpread:F2}%）"
            : $"符合 {StandardName} {clause}（3 次极差 {spread3:F2}% ≤ {AllowedSpreadPercent:F2}%）：{label} = {finalAvg:F2}%";

        return new MultiTrialEvaluationResult(
            Mode: mode,
            TrialCount: usedTrials.Length,
            RequiredTrialCount: usedTrials.Length,
            IsComplete: true,
            RequiresAdditionalTrials: false,
            AverageAbilityPercent: finalAvg,
            SpreadPercent: needsAdditional ? finalSpread : spread3,
            AllowedSpreadPercent: AllowedSpreadPercent,
            SummaryText: detail);
    }

    private static MultiTrialEvaluationResult EvaluateCrevice(IReadOnlyList<double> trialAbilities)
    {
        var count = trialAbilities.Count;
        var firstTwo = trialAbilities.Take(2).ToArray();
        var avg = Math.Round(firstTwo.Average(), 2);
        var spread = Math.Round(firstTwo.Max() - firstTwo.Min(), 2);

        if (count < 2)
        {
            var summary = count == 0
                ? $"尚未计入试验数据，请至少添加 2 次独立试验（{StandardName} 5.2.3）。"
                : $"已计入 {count}/2 次试验（当前 {avg:F2}%），按 {StandardName} 5.2.3 尚需 1 次独立试验。";

            return new MultiTrialEvaluationResult(
                Mode: TestMode.FloorCrevice,
                TrialCount: count,
                RequiredTrialCount: 2,
                IsComplete: false,
                RequiresAdditionalTrials: false,
                AverageAbilityPercent: avg,
                SpreadPercent: spread,
                AllowedSpreadPercent: null,
                SummaryText: summary);
        }

        return new MultiTrialEvaluationResult(
            Mode: TestMode.FloorCrevice,
            TrialCount: 2,
            RequiredTrialCount: 2,
            IsComplete: true,
            RequiresAdditionalTrials: false,
            AverageAbilityPercent: avg,
            SpreadPercent: spread,
            AllowedSpreadPercent: null,
            SummaryText: $"符合 {StandardName} 5.2.3（2 次独立试验均值）：Kcr(2) = {avg:F2}%（极差 {spread:F2}%）");
    }
}
