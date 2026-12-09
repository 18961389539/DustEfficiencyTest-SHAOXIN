using System.IO;
using ClosedXML.Excel;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

public sealed class LegacyFeatureAlignmentTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), $"DustEffLegacy_{Guid.NewGuid():N}");

    public LegacyFeatureAlignmentTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void DustCleaningCalculator_MatchesLegacyBrushAndNormalModeFormulas()
    {
        var recommended = DustCleaningCalculator.CalculateRecommendedDustWeight(280f);
        var result = DustCleaningCalculator.Calculate(
            TestMode.CarpetOrFloor,
            10f,
            400f,
            408.5f,
            280f,
            1f);

        Assert.Equal(22.75f, recommended, precision: 2);
        Assert.Equal(10f, result.InitialDustWeight, precision: 2);
        Assert.Equal(1.5f, result.FinalDustWeight, precision: 2);
        Assert.Equal(8.5f, result.EffectiveDustWeight, precision: 2);
        Assert.Equal(85f, result.DustAbilityPercent, precision: 2);
    }

    [Fact]
    public void DustCleaningCalculator_MatchesLegacyFloorCreviceFormula()
    {
        var result = DustCleaningCalculator.Calculate(
            TestMode.FloorCrevice,
            500f,
            530f,
            505f,
            280f,
            1f);

        Assert.Equal(30f, result.InitialDustWeight, precision: 2);
        Assert.Equal(5f, result.FinalDustWeight, precision: 2);
        Assert.Equal(25f, result.EffectiveDustWeight, precision: 2);
        Assert.Equal(210.45f, result.DustAbilityPercent, precision: 2);
    }

    [Fact]
    public void EnergyCalculator_MatchesLegacyUnitAreaFormula()
    {
        var result = new CarpetCleaningEnergyCalculator().Calculate(
            0.28d,
            [100d, 200d]);

        Assert.Equal(150d, result.AverageEffectivePower, precision: 2);
        Assert.Equal(714.29d, result.TotalCleaningTimeFor10SquareMeters, precision: 2);
        Assert.Equal(107142.86d, result.EnergyConsumptionFor10SquareMeters, precision: 2);
        Assert.Equal(10714.29d, result.EnergyConsumptionFor1SquareMeter, precision: 2);
    }

    [Theory]
    [InlineData("ST,GS,+ 123.45 g\r\n", 123.45f)]
    [InlineData("12.30 g\r\n", 12.30f)]
    [InlineData("WEIGHT;408.50\r\n", 408.50f)]
    public void SerialScaleReader_ParsesLegacyScaleProtocols(string raw, float expected)
    {
        var parsed = SerialScaleReader.ParseWeight(raw);
        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed.Value, precision: 2);
    }

    [Fact]
    public async Task ExcelExport_WritesFloorCreviceResultsAndUnitEnergy()
    {
        var summary = new TestSessionSummary(
            Id: 1,
            SessionName: "地板缝验证",
            StartTime: new DateTime(2026, 12, 9, 10, 0, 0),
            EndTime: new DateTime(2026, 12, 9, 10, 0, 2),
            SampleIntervalMs: 100,
            PlcIp: "192.168.6.6",
            PlcPort: 502,
            TriggerAddress: "D3002",
            DistanceAddress: "D3004",
            PressureAddress: "D3006",
            VoltageAddress: "D3008",
            CurrentAddress: "D3010",
            PowerAddress: "D3012",
            SampleCount: 2,
            CompletedCycleCount: 1,
            TargetCycleCount: 1,
            DustWeight: 500f,
            BinEmptyWeight: 530f,
            BinAfterWeight: 505f,
            TestMode: TestMode.FloorCrevice,
            BrushWidthMillimeters: 280f,
            CreviceLengthMeters: 1f);
        var samples = new List<MeasurementSample>
        {
            new(1, summary.StartTime, 0, 1, 50, 120f, 220f, 8f, 100f, StartPosition: 20, EndPosition: 500),
            new(2, summary.StartTime.AddMilliseconds(100), 100, 1, 100, 121f, 220f, 8f, 200f, StartPosition: 20, EndPosition: 500)
        };
        var outputPath = Path.Combine(_tempDir, "floor-crevice.xlsx");

        await new DataExportService().ExportToExcelAsync(outputPath, summary, samples);

        using var workbook = new XLWorkbook(outputPath);
        var worksheet = workbook.Worksheet("60312测试记录");
        Assert.Equal("地板缝模式", worksheet.Cell("R5").GetString());
        Assert.Equal("地板缝吸尘能力：", worksheet.Cell("B46").GetString());
        Assert.Equal("板条净重（g）", worksheet.Cell("B47").GetString());
        Assert.Equal(25d, worksheet.Cell("P47").GetValue<double>(), precision: 2);
        Assert.Equal(210.45d, worksheet.Cell("T47").GetValue<double>(), precision: 2);
        Assert.Equal(10714.29d, worksheet.Cell("L45").GetValue<double>(), precision: 2);
    }

    [Fact]
    public void ReportPathBuilder_CreatesLegacyUniqueNames()
    {
        var timestamp = new DateTime(2026, 12, 9, 10, 2, 3, 123);
        var first = DataExportService.CreateUniqueReportPath(_tempDir, timestamp);
        File.WriteAllText(first, string.Empty);
        var second = DataExportService.CreateUniqueReportPath(_tempDir, timestamp);
        File.WriteAllText(second, string.Empty);
        var third = DataExportService.CreateUniqueReportPath(_tempDir, timestamp);

        Assert.Equal("Report_20261209_100203.xlsx", Path.GetFileName(first));
        Assert.Equal("Report_20261209_100203_123.xlsx", Path.GetFileName(second));
        Assert.Equal("Report_20261209_100203_001.xlsx", Path.GetFileName(third));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
