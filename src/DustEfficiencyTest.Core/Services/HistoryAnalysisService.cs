using System.Globalization;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

/// <summary>
/// 历史数据页面的统计与标准评定分析。
/// 异常阈值沿用 GB/T 38048.2-2021 多轮试验 3 个百分点的极差要求。
/// </summary>
public static class HistoryAnalysisService
{
    public const double OutlierDeviationThresholdPercent = StandardMultiTrialEvaluator.AllowedSpreadPercent;

    public sealed record HistoryModeStatistics(
        TestMode Mode,
        string ModeText,
        int Count,
        double AverageAbilityPercent,
        double MedianAbilityPercent,
        double MinAbilityPercent,
        double MaxAbilityPercent,
        double SpreadPercent,
        string AccentHex);

    public sealed record HistoryStandardEvaluation(
        TestMode Mode,
        string ModeText,
        string StandardClause,
        int TrialCount,
        int RequiredTrialCount,
        bool IsComplete,
        bool RequiresAdditionalTrials,
        double AverageAbilityPercent,
        double SpreadPercent,
        string SummaryText);

    public sealed record HistoryAnalysisResult(
        IReadOnlyList<HistoryModeStatistics> ModeStatistics,
        IReadOnlyList<HistoryStandardEvaluation> StandardEvaluations,
        int OutlierCount,
        double AverageAbilityPercent)
    {
        public static HistoryAnalysisResult Empty { get; } =
            new([], [], 0, 0);
    }

    /// <summary>按测试日期汇总的记录数、除尘能力与异常数。</summary>
    public sealed record HistoryDailyStatistic(
        DateTime Date,
        int Count,
        double AverageAbilityPercent,
        double MinAbilityPercent,
        double MaxAbilityPercent,
        int OutlierCount);

    /// <summary>除尘能力分布区间（用于定位集中区间与离群区间）。</summary>
    public sealed record HistoryAbilityBucket(
        string RangeText,
        double LowerBound,
        double UpperBound,
        int Count,
        double Percentage);

    /// <summary>单条记录采样数据的质量诊断。</summary>
    public sealed record HistorySampleQuality(
        int TotalCount,
        int ValidCount,
        int InvalidCount,
        double ValidRatePercent,
        double AverageIntervalMs,
        double PowerMin,
        double PowerMax,
        double PressureMin,
        double PressureMax);

    public static bool IsOutlier(double dustAbilityPercent, double averageAbilityPercent) =>
        Math.Abs(dustAbilityPercent - averageAbilityPercent) > OutlierDeviationThresholdPercent;

    public static HistoryAnalysisResult Analyze(
        IReadOnlyList<TestSessionSummary> sessions,
        double averageAbilityPercent)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count == 0)
        {
            return HistoryAnalysisResult.Empty;
        }

        var modeOrder = new[] { TestMode.Carpet, TestMode.HardFloor, TestMode.FloorCrevice };
        var modeStats = new List<HistoryModeStatistics>(3);
        var evaluations = new List<HistoryStandardEvaluation>(3);

        foreach (var mode in modeOrder)
        {
            double[] abilities = sessions
                .Where(item => item.TestMode == mode)
                .Select(item => (double)item.DustAbilityPercent)
                .OrderBy(value => value)
                .ToArray();
            if (abilities.Length == 0)
            {
                continue;
            }

            var min = abilities[0];
            var max = abilities[^1];
            var median = abilities.Length % 2 == 0
                ? (abilities[abilities.Length / 2 - 1] + abilities[abilities.Length / 2]) / 2.0
                : abilities[abilities.Length / 2];

            modeStats.Add(new HistoryModeStatistics(
                Mode: mode,
                ModeText: FormatMode(mode),
                Count: abilities.Length,
                AverageAbilityPercent: abilities.Average(),
                MedianAbilityPercent: median,
                MinAbilityPercent: min,
                MaxAbilityPercent: max,
                SpreadPercent: max - min,
                AccentHex: GetModeAccentHex(mode)));

            var evaluation = StandardMultiTrialEvaluator.Evaluate(mode, abilities);
            evaluations.Add(new HistoryStandardEvaluation(
                Mode: mode,
                ModeText: FormatMode(mode),
                StandardClause: GetStandardClause(mode),
                TrialCount: evaluation.TrialCount,
                RequiredTrialCount: evaluation.RequiredTrialCount,
                IsComplete: evaluation.IsComplete,
                RequiresAdditionalTrials: evaluation.RequiresAdditionalTrials,
                AverageAbilityPercent: evaluation.AverageAbilityPercent,
                SpreadPercent: evaluation.SpreadPercent,
                SummaryText: evaluation.SummaryText));
        }

        var outlierCount = sessions.Count(item =>
            IsOutlier(item.DustAbilityPercent, averageAbilityPercent));

        return new HistoryAnalysisResult(modeStats, evaluations, outlierCount, averageAbilityPercent);
    }

    /// <summary>按测试日期升序汇总记录数、能力极值与异常数。</summary>
    public static IReadOnlyList<HistoryDailyStatistic> GetDailyStatistics(
        IReadOnlyList<TestSessionSummary> sessions,
        double averageAbilityPercent)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var groups = new Dictionary<DateTime, List<TestSessionSummary>>();
        foreach (var session in sessions)
        {
            var day = session.StartTime.Date;
            if (!groups.TryGetValue(day, out var list))
            {
                list = new List<TestSessionSummary>();
                groups[day] = list;
            }

            list.Add(session);
        }

        var result = new List<HistoryDailyStatistic>(groups.Count);
        foreach (var (day, list) in groups.OrderBy(item => item.Key))
        {
            var min = double.MaxValue;
            var max = double.MinValue;
            double sum = 0;
            var outliers = 0;
            foreach (var session in list)
            {
                var ability = session.DustAbilityPercent;
                sum += ability;
                if (ability < min)
                {
                    min = ability;
                }

                if (ability > max)
                {
                    max = ability;
                }

                if (IsOutlier(ability, averageAbilityPercent))
                {
                    outliers++;
                }
            }

            result.Add(new HistoryDailyStatistic(
                day, list.Count, sum / list.Count, min, max, outliers));
        }

        return result;
    }

    /// <summary>
    /// 按自适应步长将除尘能力划分为最多 8 个连续区间，用于观察能力分布与集中区间。
    /// </summary>
    public static IReadOnlyList<HistoryAbilityBucket> GetAbilityDistribution(
        IReadOnlyList<TestSessionSummary> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count == 0)
        {
            return [];
        }

        var min = double.MaxValue;
        var max = double.MinValue;
        foreach (var session in sessions)
        {
            var ability = session.DustAbilityPercent;
            if (ability < min)
            {
                min = ability;
            }

            if (ability > max)
            {
                max = ability;
            }
        }

        var span = Math.Max(max - min, 1);
        var step = span <= 8 ? 2
            : span <= 20 ? 4
            : span <= 50 ? 10
            : 20;
        var start = Math.Floor(min / step) * step;
        var needed = (int)Math.Ceiling((max - start) / step) + 1;
        if (needed > 8)
        {
            step = Math.Max(step, (int)(Math.Ceiling((max - start) / 7.0 / 5.0) * 5));
            start = Math.Floor(min / step) * step;
            needed = (int)Math.Ceiling((max - start) / step) + 1;
        }

        var bucketCount = Math.Clamp(needed, 1, 8);
        var counts = new int[bucketCount];
        foreach (var session in sessions)
        {
            var index = (int)Math.Floor((session.DustAbilityPercent - start) / step);
            index = Math.Clamp(index, 0, bucketCount - 1);
            counts[index]++;
        }

        var buckets = new List<HistoryAbilityBucket>(bucketCount);
        for (var i = 0; i < bucketCount; i++)
        {
            var lower = start + i * step;
            var upper = lower + step;
            var rangeText = $"{lower.ToString("F0", CultureInfo.InvariantCulture)}~{upper.ToString("F0", CultureInfo.InvariantCulture)}%";
            buckets.Add(new HistoryAbilityBucket(
                rangeText, lower, upper, counts[i], counts[i] * 100.0 / sessions.Count));
        }

        return buckets;
    }

    /// <summary>基于已加载采样点诊断有效点占比、实测采样间隔与功率/压力波动范围。</summary>
    public static HistorySampleQuality AnalyzeSampleQuality(
        IReadOnlyList<MeasurementSample> samples,
        int configuredIntervalMs)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
        {
            return new HistorySampleQuality(0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        var validCount = 0;
        double intervalSum = 0;
        var intervalCount = 0;
        var powerMin = double.MaxValue;
        var powerMax = double.MinValue;
        var pressureMin = double.MaxValue;
        var pressureMax = double.MinValue;
        DateTime? previousTimestamp = null;

        foreach (var sample in samples)
        {
            if (previousTimestamp is DateTime prev)
            {
                var delta = (sample.Timestamp - prev).TotalMilliseconds;
                if (delta > 0)
                {
                    intervalSum += delta;
                    intervalCount++;
                }
            }

            previousTimestamp = sample.Timestamp;
            if (!sample.IsInPositionRange)
            {
                continue;
            }

            validCount++;
            if (sample.Power < powerMin)
            {
                powerMin = sample.Power;
            }

            if (sample.Power > powerMax)
            {
                powerMax = sample.Power;
            }

            if (sample.Pressure < pressureMin)
            {
                pressureMin = sample.Pressure;
            }

            if (sample.Pressure > pressureMax)
            {
                pressureMax = sample.Pressure;
            }
        }

        // 若全部为无效点，则退化为全量点的波动范围，避免显示 0~0
        if (validCount == 0)
        {
            foreach (var sample in samples)
            {
                powerMin = Math.Min(powerMin, sample.Power);
                powerMax = Math.Max(powerMax, sample.Power);
                pressureMin = Math.Min(pressureMin, sample.Pressure);
                pressureMax = Math.Max(pressureMax, sample.Pressure);
            }
        }

        return new HistorySampleQuality(
            samples.Count,
            validCount,
            samples.Count - validCount,
            validCount * 100.0 / samples.Count,
            intervalCount > 0 ? intervalSum / intervalCount : configuredIntervalMs,
            powerMin == double.MaxValue ? 0 : powerMin,
            powerMax == double.MinValue ? 0 : powerMax,
            pressureMin == double.MaxValue ? 0 : pressureMin,
            pressureMax == double.MinValue ? 0 : pressureMax);
    }

    public static string GetModeAccentHex(TestMode mode) => mode switch
    {
        TestMode.HardFloor => "#7EE787",
        TestMode.FloorCrevice => "#E3B341",
        _ => "#58A6FF"
    };

    public static string GetStandardClause(TestMode mode) => mode switch
    {
        TestMode.HardFloor => "GB/T 38048.2-2021 5.1.6 · KB(3)/KB(5)",
        TestMode.FloorCrevice => "GB/T 38048.2-2021 5.2.3 · Kcr(2)",
        _ => "GB/T 38048.2-2021 5.3.7 · KT(3)/KT(5)"
    };

    public static string FormatMode(TestMode mode) => mode switch
    {
        TestMode.HardFloor => "硬地板模式",
        TestMode.FloorCrevice => "地板缝模式",
        _ => "地毯模式"
    };
}
