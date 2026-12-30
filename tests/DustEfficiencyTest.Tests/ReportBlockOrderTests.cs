using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using Xunit;

namespace DustEfficiencyTest.Tests;

public sealed class ReportBlockOrderTests
{
    [Fact]
    public void BuildCycleGrids_From200To900_Puts200To900SegmentFirst()
    {
        var points = new List<MeasurementSample>();
        // 第一段：从 200 mm 出发（Push），100 ms ≈ 250 mm、1300 ms ≈ 850 mm
        for (var k = 0; k < 13; k++)
        {
            points.Add(MakeSample(250d + k * 50d, (k + 1) * 100d, ForceDirection.Push, 200, 900));
        }

        // 第二段：从 900 mm 返回（Pull），100 ms ≈ 850 mm、1300 ms ≈ 250 mm
        for (var k = 0; k < 13; k++)
        {
            points.Add(MakeSample(850d - k * 50d, (k + 1) * 100d, ForceDirection.Pull, 200, 900));
        }

        var groups = new List<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)>
        {
            (1, points, points)
        };
        var grids = DataExportService.BuildCycleGrids(groups, 1, 1);
        var grid = grids[0];

        Assert.True(grid.FirstBlockIsPush);
        Assert.Equal(250d, grid.Positions[0], 1);
        Assert.Equal(850d, grid.Positions[12], 1);
        Assert.Equal(850d, grid.Positions[13], 1);
        Assert.Equal(250d, grid.Positions[25], 1);
        Assert.Equal(("推力均值", "拉力均值"), DataExportService.GetForceAverageLabels(grid.FirstBlockIsPush, false));
        Assert.Equal(("Average push force", "Average pull force"), DataExportService.GetForceAverageLabels(grid.FirstBlockIsPush, true));
    }

    [Fact]
    public void BuildCycleGrids_From900To200_Puts900To200SegmentFirst()
    {
        var points = new List<MeasurementSample>();
        for (var k = 0; k < 13; k++)
        {
            points.Add(MakeSample(850d - k * 50d, (k + 1) * 100d, ForceDirection.Pull, 900, 200));
        }

        for (var k = 0; k < 13; k++)
        {
            points.Add(MakeSample(250d + k * 50d, (k + 1) * 100d, ForceDirection.Push, 900, 200));
        }

        var groups = new List<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)>
        {
            (1, points, points)
        };
        var grids = DataExportService.BuildCycleGrids(groups, 1, 1);
        var grid = grids[0];

        Assert.False(grid.FirstBlockIsPush);
        Assert.Equal(850d, grid.Positions[0], 1);
        Assert.Equal(250d, grid.Positions[12], 1);
        Assert.Equal(250d, grid.Positions[13], 1);
        Assert.Equal(850d, grid.Positions[25], 1);
        Assert.Equal(("拉力均值", "推力均值"), DataExportService.GetForceAverageLabels(grid.FirstBlockIsPush, false));
    }

    private static MeasurementSample MakeSample(
        double distance, double elapsedMs, ForceDirection direction, double startPos, double endPos) =>
        new(
            SampleIndex: 0,
            Timestamp: DateTime.Now,
            ElapsedMs: elapsedMs,
            TriggerValue: 1,
            Distance: distance,
            Pressure: 14f,
            Voltage: 220f,
            Current: 0f,
            Power: 0f,
            CycleNumber: 1,
            CycleElapsedMs: elapsedMs,
            StartPosition: startPos,
            EndPosition: endPos,
            ForceDirection: direction);
}
