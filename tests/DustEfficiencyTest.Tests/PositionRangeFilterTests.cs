using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

public sealed class PositionRangeFilterTests
{
    [Theory]
    [InlineData(20, 20, 440, true)]     // 下界包含
    [InlineData(440, 20, 440, true)]    // 上界包含
    [InlineData(100, 20, 440, true)]
    [InlineData(19.9, 20, 440, false)]  // 低于下界
    [InlineData(440.1, 20, 440, false)] // 高于上界
    [InlineData(0, 20, 440, false)]
    [InlineData(-5, 20, 440, false)]
    [InlineData(100, 440, 20, true)]    // 起止顺序颠倒时按较小/较大值取区间
    [InlineData(10, 440, 20, false)]
    [InlineData(450, 440, 20, false)]
    [InlineData(100, 0, 440, true)]     // 仅配置上界
    [InlineData(500, 0, 440, false)]
    [InlineData(100, 0, 0, true)]       // 起止均未配置：退化为仅 距离 > 0
    [InlineData(0, 0, 0, false)]
    [InlineData(-5, 0, 0, false)]
    public void IsValid_RespectsPositionRangeAndBounds(double distance, double start, double end, bool expected)
    {
        Assert.Equal(expected, PositionRangeFilter.IsValid(distance, start, end));
    }

    [Fact]
    public void MeasurementSample_ValidityUsesRecordedStartAndEndPosition()
    {
        var sample = new MeasurementSample(
            1, DateTime.Now, 100, 1, Distance: 100, 1f, 1f, 1f, 1f,
            StartPosition: 20, EndPosition: 440);

        Assert.True(sample.IsInPositionRange);
        Assert.False((sample with { Distance = 10 }).IsInPositionRange);
        Assert.False((sample with { Distance = 450 }).IsInPositionRange);
        Assert.False((sample with { Distance = 0 }).IsInPositionRange);
        Assert.True((sample with { StartPosition = 0, EndPosition = 0 }).IsInPositionRange);
    }

    [Fact]
    public void LiveReadings_ValidityUsesStartAndEndPosition()
    {
        var live = new LiveReadingsEventArgs
        {
            Distance = 100,
            StartPosition = 20,
            EndPosition = 440
        };

        Assert.True(live.IsInPositionRange);
        Assert.False(new LiveReadingsEventArgs { Distance = 10, StartPosition = 20, EndPosition = 440 }.IsInPositionRange);
        Assert.False(new LiveReadingsEventArgs { Distance = 450, StartPosition = 20, EndPosition = 440 }.IsInPositionRange);
        Assert.True(new LiveReadingsEventArgs { Distance = 450, StartPosition = 0, EndPosition = 0 }.IsInPositionRange);
    }
}
