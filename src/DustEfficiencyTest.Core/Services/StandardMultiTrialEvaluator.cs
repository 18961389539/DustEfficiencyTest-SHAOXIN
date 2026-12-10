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

public static class StandardMultiTrialEvaluator
{
    public static MultiTrialEvaluationResult Evaluate(
        TestMode mode,
        IReadOnlyList<double> trialAbilities)
    {
        ArgumentNullException.ThrowIfNull(trialAbilities);

        var count = trialAbilities.Count;
        if (count == 0)
        {
            var initialReq = mode switch
            {
                TestMode.HardFloor => 3,
                TestMode.FloorCrevice => 2,
                _ => 2
            };
            return new MultiTrialEvaluationResult(
                Mode: mode,
                TrialCount: 0,
                RequiredTrialCount: initialReq,
                IsComplete: false,
                RequiresAdditionalTrials: false,
                AverageAbilityPercent: 0d,
                SpreadPercent: 0d,
                AllowedSpreadPercent: null,
                SummaryText: $"尚未计入试验数据，请至少添加 {initialReq} 次独立试验。");
        }

        if (mode == TestMode.HardFloor)
        {
            if (count < 3)
            {
                var currentAvg = Math.Round(trialAbilities.Average(), 2);
                var currentSpread = Math.Round(trialAbilities.Max() - trialAbilities.Min(), 2);
                return new MultiTrialEvaluationResult(
                    Mode: mode,
                    TrialCount: count,
                    RequiredTrialCount: 3,
                    IsComplete: false,
                    RequiresAdditionalTrials: false,
                    AverageAbilityPercent: currentAvg,
                    SpreadPercent: currentSpread,
                    AllowedSpreadPercent: null,
                    SummaryText: $"已计入 {count}/3 次试验（当前均值 {currentAvg:F2}%），尚需 {3 - count} 次独立试验。");
            }

            var firstThree = trialAbilities.Take(3).ToArray();
            var mean3 = firstThree.Average();
            var spread3 = firstThree.Max() - firstThree.Min();
            var threshold = mean3 < 90d ? 3d : 0.3d * (100d - mean3);
            var roundedThreshold = Math.Round(threshold, 2);
            var needsAdditional = spread3 > threshold;

            if (needsAdditional && count < 5)
            {
                return new MultiTrialEvaluationResult(
                    Mode: mode,
                    TrialCount: count,
                    RequiredTrialCount: 5,
                    IsComplete: false,
                    RequiresAdditionalTrials: true,
                    AverageAbilityPercent: Math.Round(mean3, 2),
                    SpreadPercent: Math.Round(spread3, 2),
                    AllowedSpreadPercent: roundedThreshold,
                    SummaryText: $"前 3 次均值 {mean3:F2}%，极差 {spread3:F2}% > 允许阈值 {roundedThreshold:F2}%，按 5.1.6 需追加 {5 - count} 次试验取 5 次均值。");
            }

            var usedTrials = needsAdditional ? trialAbilities.Take(5).ToArray() : firstThree;
            var finalAvg = Math.Round(usedTrials.Average(), 2);
            var finalSpread = Math.Round(usedTrials.Max() - usedTrials.Min(), 2);
            var label = needsAdditional ? "Kp(5)" : "Kp(3)";
            var detail = needsAdditional
                ? $"前 3 次极差超限，已按 5.1.6 完成 5 次试验：{label} = {finalAvg:F2}%（5 次极差 {finalSpread:F2}%）"
                : $"符合 5.1.6（极差 {finalSpread:F2}% ≤ {roundedThreshold:F2}%）：{label} = {finalAvg:F2}%";

            return new MultiTrialEvaluationResult(
                Mode: mode,
                TrialCount: usedTrials.Length,
                RequiredTrialCount: usedTrials.Length,
                IsComplete: true,
                RequiresAdditionalTrials: false,
                AverageAbilityPercent: finalAvg,
                SpreadPercent: finalSpread,
                AllowedSpreadPercent: roundedThreshold,
                SummaryText: detail);
        }

        if (mode == TestMode.FloorCrevice)
        {
            var avg = Math.Round(trialAbilities.Take(2).Average(), 2);
            var spread = Math.Round(trialAbilities.Take(2).Max() - trialAbilities.Take(2).Min(), 2);
            if (count < 2)
            {
                return new MultiTrialEvaluationResult(
                    Mode: mode,
                    TrialCount: count,
                    RequiredTrialCount: 2,
                    IsComplete: false,
                    RequiresAdditionalTrials: false,
                    AverageAbilityPercent: avg,
                    SpreadPercent: spread,
                    AllowedSpreadPercent: null,
                    SummaryText: $"已计入 {count}/2 次试验（当前 {avg:F2}%），按 5.2.3 尚需 1 次独立试验。");
            }

            return new MultiTrialEvaluationResult(
                Mode: mode,
                TrialCount: 2,
                RequiredTrialCount: 2,
                IsComplete: true,
                RequiresAdditionalTrials: false,
                AverageAbilityPercent: avg,
                SpreadPercent: spread,
                AllowedSpreadPercent: null,
                SummaryText: $"符合 5.2.3（2 次独立试验均值）：Ke(2) = {avg:F2}%（极差 {spread:F2}%）");
        }

        var carpetAvg = Math.Round(trialAbilities.Average(), 2);
        var carpetSpread = Math.Round(trialAbilities.Max() - trialAbilities.Min(), 2);
        return new MultiTrialEvaluationResult(
            Mode: mode,
            TrialCount: count,
            RequiredTrialCount: Math.Max(2, count),
            IsComplete: count >= 2,
            RequiresAdditionalTrials: false,
            AverageAbilityPercent: carpetAvg,
            SpreadPercent: carpetSpread,
            AllowedSpreadPercent: null,
            SummaryText: count >= 2
                ? $"已计入 {count} 次地毯独立试验：均值 = {carpetAvg:F2}%（极差 {carpetSpread:F2}%）"
                : $"已计入 1 次地毯试验（{carpetAvg:F2}%），建议再测至少 1 次取均值。");
    }
}
