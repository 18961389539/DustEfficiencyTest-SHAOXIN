namespace DustEfficiencyTest.Core.Services;

/// <summary>位置起止计时门的状态变化。</summary>
internal enum PositionTimingTransition
{
    /// <summary>起止位置未配置（无效），退回按触发信号计时。</summary>
    Disabled,

    /// <summary>距离进入有效区间，开始一个新的单程计时。</summary>
    Started,

    /// <summary>仍在有效区间内，单程计时继续。</summary>
    Continuing,

    /// <summary>距离离开有效区间，结束当前单程计时。</summary>
    Stopped
}

/// <summary>
/// 用 PLC 读回的「过滤起始位置 / 过滤结束位置」控制单程计时起止（纯逻辑，不依赖 IO）：
/// 距离从区间外进入闭区间 [min(start,end), max(start,end)] 时启动单程计时，
/// 离开该区间时结束计时；每个单程的时间轴都从 0 ms 重新计算。
/// 起止位置均未配置（或不构成有效区间）时退化为 Disabled，由调用方按触发信号计时。
/// </summary>
internal sealed class PositionTimingGate
{
    private bool _hasPreviousTick;
    private double _previousDistance;
    private double _previousElapsedMs;
    private bool _previousInside;
    private double _low;
    private double _high;
    private int _segmentNumber;

    public bool Active { get; private set; }

    /// <summary>当前单程计时起点的会话相对毫秒数（线性插值到跨过边界的时刻）。</summary>
    public double SegmentStartElapsedMs { get; private set; }

    public int SegmentNumber => _segmentNumber;

    public void Reset()
    {
        Active = false;
        _hasPreviousTick = false;
        _previousInside = false;
    }

    /// <summary>
    /// 处理一个 20 ms 采样点。
    /// </summary>
    /// <param name="distance">当前距离（mm）。</param>
    /// <param name="startPosition">PLC 读回的过滤起始位置（mm）。</param>
    /// <param name="endPosition">PLC 读回的过滤结束位置（mm）。</param>
    /// <param name="sessionElapsedMs">当前采样点相对会话起点的毫秒数。</param>
    public PositionTimingTransition Process(
        double distance,
        double startPosition,
        double endPosition,
        double sessionElapsedMs)
    {
        if (!TryGetRange(startPosition, endPosition, out var low, out var high))
        {
            var wasActive = Active;
            Reset();
            return wasActive ? PositionTimingTransition.Stopped : PositionTimingTransition.Disabled;
        }

        _low = low;
        _high = high;
        var inside = distance > 0d && distance >= low && distance <= high;
        var transition = PositionTimingTransition.Continuing;

        if (!Active && inside)
        {
            Active = true;
            _segmentNumber++;
            SegmentStartElapsedMs = EstimateBoundaryCrossingMs(distance, sessionElapsedMs, entering: true);
            transition = PositionTimingTransition.Started;
        }
        else if (Active && !inside)
        {
            Active = false;
            transition = PositionTimingTransition.Stopped;
        }

        _previousDistance = distance;
        _previousElapsedMs = sessionElapsedMs;
        _previousInside = inside;
        _hasPreviousTick = true;
        return transition;
    }

    private bool TryGetRange(double startPosition, double endPosition, out double low, out double high)
    {
        low = 0d;
        high = 0d;
        if (!double.IsFinite(startPosition) || !double.IsFinite(endPosition))
        {
            return false;
        }

        low = Math.Min(startPosition, endPosition);
        high = Math.Max(startPosition, endPosition);
        return low > 0d && high > low;
    }

    /// <summary>
    /// 由上一拍区间外距离与当前拍区间内距离线性插值，估算跨过 200/900 mm 边界的真实时刻；
    /// 无有效的上一拍时直接用当前拍时刻。
    /// </summary>
    private double EstimateBoundaryCrossingMs(double distance, double sessionElapsedMs, bool entering)
    {
        if (!entering || !_hasPreviousTick || _previousInside)
        {
            return sessionElapsedMs;
        }

        var boundary = _previousDistance < _low ? _low : _high;
        var span = distance - _previousDistance;
        if (Math.Abs(span) < 1e-9)
        {
            return sessionElapsedMs;
        }

        var ratio = (boundary - _previousDistance) / span;
        if (ratio < 0d || ratio > 1d)
        {
            return sessionElapsedMs;
        }

        return _previousElapsedMs + ratio * (sessionElapsedMs - _previousElapsedMs);
    }
}
