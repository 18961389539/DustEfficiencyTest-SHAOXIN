using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

/// <summary>状态机输出的动作：轮询循环按顺序执行（触发事件、重启计时）。</summary>
internal abstract record AcquisitionAction;

internal sealed record SessionStartedAction(DateTime StartTime, AcquisitionSettings SettingsSnapshot, int TargetCycleCount) : AcquisitionAction;

internal sealed record SessionResumedAction(DateTime StartTime, AcquisitionSettings SettingsSnapshot, int TargetCycleCount) : AcquisitionAction;

internal sealed record CycleStartedAction(int CycleNumber, int TargetCycleCount) : AcquisitionAction;

internal sealed record CycleCompletedAction(int CycleNumber, int TargetCycleCount, int SamplesInCycle, long TotalSampleCount) : AcquisitionAction;

internal sealed record SessionCompletedAction(DateTime EndTime, long SampleCount, int CompletedCycleCount, int TargetCycleCount, bool TargetReached) : AcquisitionAction;

internal enum TickTransitionKind
{
    None,
    TriggerStart,
    TriggerStop,
    CycleReset,
    CycleIncremented
}

/// <summary>一次轮询快照经状态机处理后的结论。</summary>
/// <param name="Actions">需按顺序执行的动作。</param>
/// <param name="SkipSampleThisTick">为 true 时本拍只处理状态切换，不产生 20 ms 样本。</param>
/// <param name="Transition">发生的状态切换类型（用于日志与测试）。</param>
internal sealed record TickDecision(
    IReadOnlyList<AcquisitionAction> Actions,
    bool SkipSampleThisTick,
    TickTransitionKind Transition)
{
    public static TickDecision None { get; } = new(Array.Empty<AcquisitionAction>(), false, TickTransitionKind.None);
}

/// <summary>
/// 采集会话状态机（纯逻辑，不依赖计时器/IO，可直接用虚拟时间做单元测试）。
/// 负责：触发上升/停止判定、PLC 周期号的递增/回退/归零换算、会话开始/续测/完成。
/// 在需要提交当前轮次半轮已到达网格点的时机（触发停止、周期切换/归零）会先调用调用方提供的
/// <c>flushPending</c> 回调，使事件负载中的样本计数包含刚提交的半轮点（与旧实现时序一致）。
/// </summary>
internal sealed class AcquisitionSessionStateMachine
{
    private readonly TimeProvider _timeProvider;
    private int _trackedGeneration;

    public AcquisitionSessionStateMachine(TimeProvider timeProvider, int initialGeneration)
    {
        _timeProvider = timeProvider;
        _trackedGeneration = initialGeneration;
        ZeroCycleLatched = false;
    }

    public bool HasExistingSession { get; private set; }
    public bool SessionActive { get; private set; }
    public bool CycleActive { get; private set; }
    public int CyclesInSession { get; private set; }
    public int CurrentCycleNumber { get; private set; }
    public int LastEffectiveCycle { get; private set; }
    public int SamplesInCycle { get; private set; }
    public long TotalSampleCount { get; private set; }
    public bool ZeroCycleLatched { get; private set; }

    /// <summary>每成功发布一个 100 ms 网格样本时由循环登记，用于样本计数与事件负载。</summary>
    public void RegisterEmittedSample(int count = 1)
    {
        TotalSampleCount += count;
        SamplesInCycle += count;
    }

    /// <summary>处理一个 20 ms 轮询快照，返回应按顺序执行的动作。</summary>
    /// <param name="flushPending">提交当前轮次缓冲中已到达的 100 ms 网格点（内部登记样本计数并清空缓冲）。</param>
    public TickDecision Process(
        int triggerValue,
        int rawCycleCount,
        AcquisitionSettings cfg,
        int currentGeneration,
        Action flushPending)
    {
        var now = _timeProvider.GetLocalNow().DateTime;
        var actions = new List<AcquisitionAction>(4);

        if (currentGeneration != _trackedGeneration)
        {
            _trackedGeneration = currentGeneration;
            // 清空会话语义跟踪：下一次触发按新测试开始。正在进行的物理周期不打断（界面“清空视图”语义）。
            HasExistingSession = false;
            LastEffectiveCycle = 0;
            ZeroCycleLatched = false;
        }

        // 1) 触发电平达到启动值且当前无周期：开启/续接采集周期（上升沿语义）。
        if (!CycleActive && triggerValue == cfg.TriggerStartValue)
        {
            var isZeroCycle = rawCycleCount <= 0;
            var effectiveCycle = isZeroCycle ? 1 : rawCycleCount;
            ZeroCycleLatched = isZeroCycle;

            if (isZeroCycle || !HasExistingSession || effectiveCycle <= LastEffectiveCycle)
            {
                HasExistingSession = true;
                SessionActive = true;
                TotalSampleCount = 0;
                CyclesInSession = 1;
                CurrentCycleNumber = effectiveCycle;
                LastEffectiveCycle = effectiveCycle;
                actions.Add(new SessionStartedAction(now, cfg.Clone(), CurrentCycleNumber));
            }
            else
            {
                SessionActive = true;
                CyclesInSession++;
                CurrentCycleNumber = effectiveCycle;
                LastEffectiveCycle = effectiveCycle;
                actions.Add(new SessionResumedAction(now, cfg.Clone(), CurrentCycleNumber));
            }

            CycleActive = true;
            SamplesInCycle = 0;
            actions.Add(new CycleStartedAction(CurrentCycleNumber, CurrentCycleNumber));
            return new TickDecision(actions, SkipSampleThisTick: true, TickTransitionKind.TriggerStart);
        }

        // 2) 触发回到停止值：提交已到达的网格点并正常收尾当前会话。
        if (CycleActive && triggerValue == cfg.TriggerStopValue)
        {
            flushPending();
            CycleActive = false;
            SessionActive = false;
            actions.Add(new CycleCompletedAction(CurrentCycleNumber, CurrentCycleNumber, SamplesInCycle, TotalSampleCount));
            actions.Add(new SessionCompletedAction(now, TotalSampleCount, CyclesInSession, CurrentCycleNumber, TargetReached: true));
            return new TickDecision(actions, SkipSampleThisTick: true, TickTransitionKind.TriggerStop);
        }

        // 3) 空闲时只记录“次数已归零/新测试已复位”，不在此刻清空任何界面状态。
        if (!CycleActive)
        {
            if (rawCycleCount <= 0)
            {
                if (!ZeroCycleLatched)
                {
                    ZeroCycleLatched = true;
                    if (HasExistingSession)
                    {
                        HasExistingSession = false;
                        LastEffectiveCycle = 0;
                        TotalSampleCount = 0;
                        CyclesInSession = 0;
                        CurrentCycleNumber = 0;
                        SamplesInCycle = 0;
                    }
                }
            }
            else
            {
                ZeroCycleLatched = false;
            }

            return TickDecision.None;
        }

        // 4) 采集周期内：跟随 PLC 周期号变化。
        var isZero = rawCycleCount <= 0;
        var resetByZeroCycle = isZero && !ZeroCycleLatched;
        ZeroCycleLatched = isZero;
        var nextEffectiveCycle = isZero ? 1 : rawCycleCount;

        if (resetByZeroCycle || nextEffectiveCycle < LastEffectiveCycle)
        {
            // 周期/会话切换：先提交旧周期已到达的网格点并收尾旧会话，再以新周期开启新会话。
            flushPending();
            actions.Add(new CycleCompletedAction(CurrentCycleNumber, CurrentCycleNumber, SamplesInCycle, TotalSampleCount));
            actions.Add(new SessionCompletedAction(now, TotalSampleCount, CyclesInSession, CurrentCycleNumber, TargetReached: true));

            TotalSampleCount = 0;
            CyclesInSession = 1;
            CurrentCycleNumber = nextEffectiveCycle;
            LastEffectiveCycle = nextEffectiveCycle;
            SamplesInCycle = 0;

            actions.Add(new SessionStartedAction(now, cfg.Clone(), CurrentCycleNumber));
            actions.Add(new CycleStartedAction(CurrentCycleNumber, CurrentCycleNumber));
            return new TickDecision(actions, SkipSampleThisTick: true, TickTransitionKind.CycleReset);
        }

        if (nextEffectiveCycle > LastEffectiveCycle)
        {
            flushPending();
            actions.Add(new CycleCompletedAction(CurrentCycleNumber, CurrentCycleNumber, SamplesInCycle, TotalSampleCount));
            CyclesInSession++;
            CurrentCycleNumber = nextEffectiveCycle;
            LastEffectiveCycle = nextEffectiveCycle;
            SamplesInCycle = 0;
            actions.Add(new CycleStartedAction(CurrentCycleNumber, CurrentCycleNumber));
            return new TickDecision(actions, SkipSampleThisTick: true, TickTransitionKind.CycleIncremented);
        }

        return TickDecision.None;
    }

    /// <summary>
    /// 异常收尾（通讯持续失败/主动停止）时的动作：调用方已先提交当前半轮已到达的网格点，
    /// 这里按最新计数补发 CycleCompleted（如仍在周期内）与 TargetReached=false 的 SessionCompleted。
    /// </summary>
    public IReadOnlyList<AcquisitionAction> BuildAbnormalShutdownActions()
    {
        if (!SessionActive)
        {
            return Array.Empty<AcquisitionAction>();
        }

        var now = _timeProvider.GetLocalNow().DateTime;
        var actions = new List<AcquisitionAction>(2);
        if (CycleActive)
        {
            actions.Add(new CycleCompletedAction(CurrentCycleNumber, CurrentCycleNumber, SamplesInCycle, TotalSampleCount));
        }

        actions.Add(new SessionCompletedAction(now, TotalSampleCount, CyclesInSession, CurrentCycleNumber, TargetReached: false));
        CycleActive = false;
        SessionActive = false;
        return actions;
    }
}
