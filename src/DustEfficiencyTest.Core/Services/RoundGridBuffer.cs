using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

/// <summary>本轮缓冲中的 20 ms 采样点及其相对本轮起点的毫秒偏移。</summary>
internal readonly record struct RoundSample(MeasurementSample Sample, double RoundElapsedMs);

/// <summary>一轮 100 ms 网格插值/尖峰处理后的结果。</summary>
internal sealed record RoundGridAssembly(
    IReadOnlyList<MeasurementSample> Samples,
    int SlotsBuilt,
    int SlotsDropped,
    int SpikesRepaired,
    bool RoundDroppedForMissingLeftNeighbor,
    double FirstRawRoundElapsedMs,
    double LastRawRoundElapsedMs)
{
    public static RoundGridAssembly Empty { get; } = new(
        Array.Empty<MeasurementSample>(), 0, 0, 0, false, 0d, 0d);
}

/// <summary>
/// 当前 1300 ms 轮次的 20 ms 原始采样缓冲与 100 ms 表格网格装配：
/// 线性插值到 100 → 1300 ms 网格；对孤立位置尖峰做按索引的修复/剔除（中间尖峰用左右邻点重插值，
/// 轮首/轮尾尖峰因无两侧参考而剔除该格），避免值相等比较误删与手工逐格筛选。
/// </summary>
internal sealed class RoundGridBuffer
{
    private const int InitialCapacity =
        DataAcquisitionService.FixedRoundDurationMs / DataAcquisitionService.FixedSampleIntervalMs + 2;

    private readonly List<RoundSample> _pending = new(InitialCapacity);

    public int CurrentRoundIndex { get; private set; }

    public int PendingCount => _pending.Count;

    public void Add(RoundSample sample) => _pending.Add(sample);

    public void ClearPending() => _pending.Clear();

    public void Reset()
    {
        _pending.Clear();
        CurrentRoundIndex = 0;
    }

    public void SetRoundIndex(int roundIndex) => CurrentRoundIndex = roundIndex;

    /// <summary>
    /// 把缓冲中的 20 ms 原始点插值成 100 ms 网格点。不修改缓冲本身，是否清空由调用方决定。
    /// </summary>
    /// <param name="allowPartial">触发结束/周期切换时，允许提交已到达网格点附近的最后一个半轮点。</param>
    /// <param name="maxAdjacentJumpMm">相邻网格点允许的最大位置跳变（mm）。</param>
    /// <param name="nextBracket">下一轮首个 20 ms 点（时间折算到本轮），用于 1300 ms 轮末网格点插值。</param>
    public RoundGridAssembly BuildGrid(bool allowPartial, double maxAdjacentJumpMm, RoundSample? nextBracket = null)
    {
        if (_pending.Count == 0)
        {
            return RoundGridAssembly.Empty;
        }

        var firstRaw = _pending[0].RoundElapsedMs;
        var lastRaw = _pending[^1].RoundElapsedMs;
        var roundBaseMs = CurrentRoundIndex * DataAcquisitionService.FixedRoundDurationMs;
        var slots = new List<MeasurementSample>(DataAcquisitionService.SamplesPerRound);

        for (var gridIndex = 0; gridIndex < DataAcquisitionService.SamplesPerRound; gridIndex++)
        {
            var targetMs = (gridIndex + 1) * DataAcquisitionService.TableSampleIntervalMs;

            // 找到把 targetMs 夹在中间的两个 20 ms 原始点。
            RoundSample? left = null;
            RoundSample? right = null;
            for (var i = 0; i < _pending.Count; i++)
            {
                var candidate = _pending[i];
                if (candidate.RoundElapsedMs <= targetMs)
                {
                    left = candidate;
                }
                else
                {
                    right = candidate;
                    break;
                }
            }

            // 1300 ms 目标点位于轮末，本轮最后一个 20 ms 点约在 1280 ms，
            // 需用下一轮首个 20 ms 点（时间折算到本轮）作为右邻点插值。
            if (right is null && nextBracket is RoundSample bracket)
            {
                right = bracket;
            }

            if (left is null)
            {
                // 本轮开头没有落在 100 ms 网格之前的原始点（轮询卡顿/轮首延迟）。
                // 不借用上一轮末点伪造网格点，整轮丢弃并记录，由诊断统计留痕。
                return new RoundGridAssembly(
                    Array.Empty<MeasurementSample>(),
                    SlotsBuilt: 0,
                    SlotsDropped: 0,
                    SpikesRepaired: 0,
                    RoundDroppedForMissingLeftNeighbor: true,
                    firstRaw,
                    lastRaw);
            }

            if (right is null)
            {
                // 周期切换/触发结束导致的半轮：只保留已到达网格点附近（≤ 半格）的最后一个点，不虚造未到达的格点。
                if (!allowPartial ||
                    targetMs - left.Value.RoundElapsedMs > DataAcquisitionService.TableSampleIntervalMs / 2d)
                {
                    continue;
                }

                right = left;
            }

            slots.Add(TableSampleGrid.Interpolate(
                left.Value.Sample,
                left.Value.RoundElapsedMs,
                right.Value.Sample,
                right.Value.RoundElapsedMs,
                targetMs,
                roundBaseMs));
        }

        var (samples, repaired, dropped) = RepairOrDropIsolatedSpikes(slots, maxAdjacentJumpMm);
        return new RoundGridAssembly(samples, slots.Count, dropped, repaired, false, firstRaw, lastRaw);
    }

    /// <summary>按索引检测单轮网格点中的孤立位置尖峰（不使用值相等比较）。</summary>
    internal static IReadOnlyList<int> FindIsolatedSpikeIndices(IReadOnlyList<MeasurementSample> samples, double maxAdjacentJumpMm)
    {
        var indices = new List<int>();
        var count = samples.Count;
        if (count < 3)
        {
            return indices;
        }

        double Jump(int a, int b) => Math.Abs(samples[a].Distance - samples[b].Distance);

        // 中间孤立尖峰：与左右邻点都超阈值，而左右邻点彼此正常（由后续判断隐含保证）。
        for (var i = 1; i < count - 1; i++)
        {
            if (Jump(i, i - 1) > maxAdjacentJumpMm && Jump(i, i + 1) > maxAdjacentJumpMm)
            {
                indices.Add(i);
            }
        }

        // 轮首尖峰：首点远离第二点，而第二点与第三点过渡正常。
        if (Jump(0, 1) > maxAdjacentJumpMm && Jump(1, 2) <= maxAdjacentJumpMm)
        {
            indices.Add(0);
        }

        // 轮尾尖峰：末点远离倒数第二点，而倒数第二点与倒数第三点过渡正常。
        if (Jump(count - 1, count - 2) > maxAdjacentJumpMm && Jump(count - 2, count - 3) <= maxAdjacentJumpMm)
        {
            indices.Add(count - 1);
        }

        indices.Sort();
        return indices;
    }

    /// <summary>
    /// 处理孤立尖峰：中间点用左右邻点位置线性重插值（保留该格时间槽，样本数不变）；
    /// 轮首/轮尾点没有两侧参考，剔除该格。返回剔除后的样本列表与修复/剔除数量。
    /// </summary>
    internal static (IReadOnlyList<MeasurementSample> Samples, int Repaired, int Dropped) RepairOrDropIsolatedSpikes(
        IReadOnlyList<MeasurementSample> samples,
        double maxAdjacentJumpMm)
    {
        var spikeIndices = FindIsolatedSpikeIndices(samples, maxAdjacentJumpMm);
        if (spikeIndices.Count == 0)
        {
            return (samples, 0, 0);
        }

        var dropSet = new HashSet<int>();
        var repaired = new MeasurementSample[samples.Count];
        for (var i = 0; i < samples.Count; i++)
        {
            repaired[i] = samples[i];
        }

        var repairedCount = 0;
        foreach (var index in spikeIndices)
        {
            if (index == 0 || index == samples.Count - 1)
            {
                dropSet.Add(index);
                continue;
            }

            var interpolatedDistance = (samples[index - 1].Distance + samples[index + 1].Distance) / 2d;
            repaired[index] = samples[index] with { Distance = interpolatedDistance };
            repairedCount++;
        }

        var result = new List<MeasurementSample>(samples.Count - dropSet.Count);
        for (var i = 0; i < samples.Count; i++)
        {
            if (!dropSet.Contains(i))
            {
                result.Add(repaired[i]);
            }
        }

        return (result, repairedCount, dropSet.Count);
    }

    /// <summary>兼容旧调用：返回剔除/修复尖峰后的样本列表。</summary>
    internal static IReadOnlyList<MeasurementSample> FilterIsolatedPositionSpikes(
        IReadOnlyList<MeasurementSample> samples,
        double maxAdjacentJumpMm)
    {
        if (samples.Count < 3)
        {
            return samples.ToArray();
        }

        return RepairOrDropIsolatedSpikes(samples, maxAdjacentJumpMm).Samples;
    }
}
