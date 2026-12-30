using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

/// <summary>
/// 把一轮内按 20 ms 采集的原始样本线性插值到固定 100 ms 表格网格点，
/// 使表格/报表中的时间列（100 → 1300 ms）与位置列严格对应，避免最近邻抽点
/// 造成的时间错配（如 1280 ms 原始点被记为 1300 ms 网格点）。
/// <para>
/// 插值口径：连续量（距离、压力、电压、电流、功率、秤重）在相邻两个 20 ms 原始点之间线性插值，
/// 其中功率是 PLC 直接测量的寄存器通道（含功率因数），按实测值插值而不由 U×I 反算，避免与 PLC 口径不一致；
/// 离散量（触发值、周期号、起止位置、施力方向）保持左侧/就近取值，不参与插值。
/// </para>
/// </summary>
internal static class TableSampleGrid
{
    /// <param name="left">目标时刻左侧（RoundElapsedMs 不大于目标）的原始样本。</param>
    /// <param name="leftElapsedMs">左样本相对本轮起点的毫秒偏移。</param>
    /// <param name="right">目标时刻右侧（RoundElapsedMs 不小于目标）的原始样本。</param>
    /// <param name="rightElapsedMs">右样本相对本轮起点的毫秒偏移。</param>
    /// <param name="targetMs">本轮内的 100 ms 网格目标时刻。</param>
    /// <param name="roundBaseMs">本轮相对周期起点的毫秒偏移（轮次序号 × 1300）。</param>
    public static MeasurementSample Interpolate(
        MeasurementSample left,
        double leftElapsedMs,
        MeasurementSample right,
        double rightElapsedMs,
        double targetMs,
        double roundBaseMs)
    {
        var cycleElapsedMs = Math.Round(roundBaseMs + targetMs, 1);
        var spanMs = rightElapsedMs - leftElapsedMs;
        if (spanMs <= 0d)
        {
            // 没有右邻点（半轮末尾的落点回退）：沿用样本自身数值，仅把时间归到网格上。
            return left with { CycleElapsedMs = cycleElapsedMs };
        }

        var t = Math.Clamp((targetMs - leftElapsedMs) / spanMs, 0d, 1d);
        double Lerp(double a, double b) => a + (b - a) * t;
        float LerpF(float a, float b) => (float)(a + ((double)b - a) * t);
        var ticks = left.Timestamp.Ticks +
                    (long)Math.Round((right.Timestamp.Ticks - left.Timestamp.Ticks) * t);

        return left with
        {
            Timestamp = new DateTime(ticks),
            ElapsedMs = Math.Round(Lerp(left.ElapsedMs, right.ElapsedMs), 1),
            Distance = Lerp(left.Distance, right.Distance),
            Pressure = LerpF(left.Pressure, right.Pressure),
            Voltage = LerpF(left.Voltage, right.Voltage),
            Current = LerpF(left.Current, right.Current),
            Power = LerpF(left.Power, right.Power),
            CycleElapsedMs = cycleElapsedMs,
            ScaleWeight = LerpF(left.ScaleWeight, right.ScaleWeight),
            StartPosition = left.StartPosition,
            EndPosition = left.EndPosition,
            TriggerValue = left.TriggerValue,
            CycleNumber = left.CycleNumber,
            // 跨推力/拉力切换点的插值点按更近的一侧决定方向，保证方向与插值位置不矛盾。
            ForceDirection = left.ForceDirection == right.ForceDirection
                ? left.ForceDirection
                : t <= 0.5d ? left.ForceDirection : right.ForceDirection,
        };
    }
}
