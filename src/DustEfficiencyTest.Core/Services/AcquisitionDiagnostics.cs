namespace DustEfficiencyTest.Core.Services;

/// <summary>采集过程诊断指标的只读快照。</summary>
public sealed record AcquisitionDiagnosticsSnapshot(
    long PollCount,
    long LatePollCount,
    long PollRetryCount,
    long PollFailureCount,
    long DecodeErrorCount,
    long ReconnectCount,
    long RoundsDropped,
    long SpikesRepaired,
    long SpikesDropped,
    double PollDurationP50Ms,
    double PollDurationP95Ms,
    double PollDurationMaxMs,
    double MaxPollIntervalMs)
{
    /// <summary>用于状态栏/日志的单行摘要。</summary>
    public string ToShortText()
    {
        if (PollCount == 0)
        {
            return "尚无采集诊断数据";
        }

        return $"轮询 {PollCount} 次 p50 {PollDurationP50Ms:F1}/p95 {PollDurationP95Ms:F1}/最大 {PollDurationMaxMs:F0} ms" +
               $" · 迟到 {LatePollCount} · 重试 {PollRetryCount} · 失败 {PollFailureCount}" +
               $" · 丢轮 {RoundsDropped} · 修峰 {SpikesRepaired} · 剔峰 {SpikesDropped}";
    }
}

/// <summary>
/// 采集质量诊断统计（线程安全）：轮询耗时分布、迟到 tick、瞬时失败/重试、
/// 解码错误、重连次数、轮次丢弃与尖峰修补数量，用于状态栏展示与会话结束日志。
/// </summary>
public sealed class AcquisitionDiagnostics
{
    private const int DurationWindow = 256;

    private readonly object _sync = new();
    private readonly double[] _recentDurationsMs = new double[DurationWindow];
    private int _durationCount;
    private int _durationNext;

    private long _pollCount;
    private long _latePollCount;
    private long _pollRetryCount;
    private long _pollFailureCount;
    private long _decodeErrorCount;
    private long _reconnectCount;
    private long _roundsDropped;
    private long _spikesRepaired;
    private long _spikesDropped;
    private double _pollDurationMaxMs;
    private double _maxPollIntervalMs;

    /// <summary>记录一次完成的轮询读取（成功或失败均由采集循环记录）。</summary>
    /// <param name="durationMs">本次读取耗时（毫秒）。</param>
    /// <param name="intervalSincePreviousPollMs">距上一次轮询开始的间隔（毫秒），首拍可传 0。</param>
    /// <param name="late">本次读取是否超过额定采样间隔。</param>
    public void RecordPoll(double durationMs, double intervalSincePreviousPollMs, bool late)
    {
        lock (_sync)
        {
            _pollCount++;
            if (late)
            {
                _latePollCount++;
            }

            if (durationMs > _pollDurationMaxMs)
            {
                _pollDurationMaxMs = durationMs;
            }

            if (intervalSincePreviousPollMs > _maxPollIntervalMs)
            {
                _maxPollIntervalMs = intervalSincePreviousPollMs;
            }

            _recentDurationsMs[_durationNext] = durationMs;
            _durationNext = (_durationNext + 1) % DurationWindow;
            if (_durationCount < DurationWindow)
            {
                _durationCount++;
            }
        }
    }

    public void RecordRetry() => Interlocked.Increment(ref _pollRetryCount);

    public void RecordPollFailure() => Interlocked.Increment(ref _pollFailureCount);

    public void RecordDecodeError() => Interlocked.Increment(ref _decodeErrorCount);

    public void RecordReconnect() => Interlocked.Increment(ref _reconnectCount);

    public void RecordRoundDropped() => Interlocked.Increment(ref _roundsDropped);

    public void RecordSpikesRepaired(int count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _spikesRepaired, count);
        }
    }

    public void RecordSpikesDropped(int count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _spikesDropped, count);
        }
    }

    /// <summary>重新开始统计（每次 StartMonitoring 时调用）。</summary>
    public void Reset()
    {
        lock (_sync)
        {
            _durationCount = 0;
            _durationNext = 0;
            _pollDurationMaxMs = 0;
            _maxPollIntervalMs = 0;
        }

        Interlocked.Exchange(ref _pollCount, 0);
        Interlocked.Exchange(ref _latePollCount, 0);
        Interlocked.Exchange(ref _pollRetryCount, 0);
        Interlocked.Exchange(ref _pollFailureCount, 0);
        Interlocked.Exchange(ref _decodeErrorCount, 0);
        Interlocked.Exchange(ref _reconnectCount, 0);
        Interlocked.Exchange(ref _roundsDropped, 0);
        Interlocked.Exchange(ref _spikesRepaired, 0);
        Interlocked.Exchange(ref _spikesDropped, 0);
    }

    public AcquisitionDiagnosticsSnapshot Snapshot()
    {
        double p50;
        double p95;
        double maxDuration;
        double maxInterval;
        lock (_sync)
        {
            p50 = PercentileLocked(0.50);
            p95 = PercentileLocked(0.95);
            maxDuration = _pollDurationMaxMs;
            maxInterval = _maxPollIntervalMs;
        }

        return new AcquisitionDiagnosticsSnapshot(
            Interlocked.Read(ref _pollCount),
            Interlocked.Read(ref _latePollCount),
            Interlocked.Read(ref _pollRetryCount),
            Interlocked.Read(ref _pollFailureCount),
            Interlocked.Read(ref _decodeErrorCount),
            Interlocked.Read(ref _reconnectCount),
            Interlocked.Read(ref _roundsDropped),
            Interlocked.Read(ref _spikesRepaired),
            Interlocked.Read(ref _spikesDropped),
            p50,
            p95,
            maxDuration,
            maxInterval);
    }

    private double PercentileLocked(double percentile)
    {
        if (_durationCount == 0)
        {
            return 0d;
        }

        var copy = new double[_durationCount];
        Array.Copy(_recentDurationsMs, copy, _durationCount);
        Array.Sort(copy);
        var index = (int)Math.Clamp(Math.Ceiling(percentile * copy.Length) - 1, 0, copy.Length - 1);
        return copy[index];
    }
}
