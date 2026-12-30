using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

public sealed class PositionTimingGateTests
{
    [Fact]
    public void Gate_StartsOnEnteringRange_InterpolatesBoundaryCrossing_AndStopsOnLeaving()
    {
        var gate = new PositionTimingGate();

        // 20 ms 步长、0.5 m/s：180 -> 220 mm 跨过 200 mm 边界，跨越时刻为 100 + 20/40 * 20 = 110 ms
        Assert.Equal(PositionTimingTransition.Continuing, gate.Process(180, 200, 900, 100));
        Assert.False(gate.Active);

        Assert.Equal(PositionTimingTransition.Started, gate.Process(220, 200, 900, 120));
        Assert.True(gate.Active);
        Assert.Equal(110d, gate.SegmentStartElapsedMs, 3);
        Assert.Equal(1, gate.SegmentNumber);

        Assert.Equal(PositionTimingTransition.Continuing, gate.Process(270, 200, 900, 140));
        Assert.Equal(PositionTimingTransition.Continuing, gate.Process(880, 200, 900, 1420));
        Assert.Equal(PositionTimingTransition.Stopped, gate.Process(920, 200, 900, 1440));
        Assert.False(gate.Active);
    }

    [Fact]
    public void Gate_RestartsTimeForEachReverseTraverse()
    {
        var gate = new PositionTimingGate();
        Assert.Equal(PositionTimingTransition.Started, gate.Process(210, 200, 900, 100));
        Assert.Equal(100d, gate.SegmentStartElapsedMs, 3);

        Assert.Equal(PositionTimingTransition.Stopped, gate.Process(910, 200, 900, 1500));
        // 910 -> 890 跨过 900 mm：1500 + 10/20 * 20 = 1510 ms
        Assert.Equal(PositionTimingTransition.Started, gate.Process(890, 200, 900, 1520));
        Assert.Equal(1510d, gate.SegmentStartElapsedMs, 3);
        Assert.Equal(2, gate.SegmentNumber);

        Assert.Equal(PositionTimingTransition.Stopped, gate.Process(190, 200, 900, 2920));
        Assert.Equal(PositionTimingTransition.Started, gate.Process(210, 200, 900, 2940));
        Assert.Equal(2930d, gate.SegmentStartElapsedMs, 3);
        Assert.Equal(3, gate.SegmentNumber);
    }

    [Fact]
    public void Gate_RejectsUnconfiguredOrDegenerateRange()
    {
        var gate = new PositionTimingGate();
        Assert.Equal(PositionTimingTransition.Disabled, gate.Process(100, 0, 0, 20));
        Assert.Equal(PositionTimingTransition.Disabled, gate.Process(100, 200, 200, 60));
        // 起止顺序颠倒时自动按小/大值排序
        Assert.Equal(PositionTimingTransition.Continuing, gate.Process(100, 500, 200, 40));
        Assert.False(gate.Active);
    }

    [Fact]
    public void Gate_HandlesReversedRegisterOrder()
    {
        var gate = new PositionTimingGate();
        Assert.Equal(PositionTimingTransition.Started, gate.Process(210, 900, 200, 100));
        Assert.True(gate.Active);
        Assert.Equal(PositionTimingTransition.Stopped, gate.Process(910, 900, 200, 1500));
    }
}
