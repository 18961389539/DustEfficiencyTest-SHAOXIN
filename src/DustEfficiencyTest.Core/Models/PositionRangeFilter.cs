namespace DustEfficiencyTest.Core.Models;

/// <summary>
/// 有效数据的区间过滤规则：距离必须大于 0，且位于「过滤起始位置」与「过滤结束位置」构成的闭区间内。
/// 起止位置顺序颠倒（如反向行程）时自动取较小值/较大值；起止位置均未配置（都不大于 0）时退化为仅按 距离 > 0 判定。
/// </summary>
public static class PositionRangeFilter
{
    public static bool IsValid(double distance, double startPosition, double endPosition)
    {
        if (!double.IsFinite(distance) || distance <= 0d)
        {
            return false;
        }

        var low = double.IsFinite(startPosition) ? startPosition : 0d;
        var high = double.IsFinite(endPosition) ? endPosition : 0d;
        if (low <= 0d && high <= 0d)
        {
            // 起止位置未配置（常见于旧数据或 PLC 未写入）：保持原有 距离 > 0 判定。
            return true;
        }

        if (low > high)
        {
            (low, high) = (high, low);
        }

        return distance >= low && distance <= high;
    }
}
