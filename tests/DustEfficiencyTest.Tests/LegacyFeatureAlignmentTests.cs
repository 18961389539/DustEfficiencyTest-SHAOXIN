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
    public void DustCleaningCalculator_MatchesStandardCarpetModeFormula()
    {
        var recommended = DustCleaningCalculator.CalculateRecommendedDustWeight(280f);
        var result = DustCleaningCalculator.Calculate(
            TestMode.Carpet,
            10f,
            400f,
            408.5f,
            280f,
            1f);

        Assert.Equal(24.50f, recommended, precision: 2);
        Assert.Equal(10f, result.InitialDustWeight, precision: 2);
        Assert.Equal(1.5f, result.FinalDustWeight, precision: 2);
        Assert.Equal(8.5f, result.EffectiveDustWeight, precision: 2);
        Assert.Equal(85f, result.DustAbilityPercent, precision: 2);
        Assert.False(result.HasInvalidWeightOrder);
    }

    [Fact]
    public void DustCleaningCalculator_MatchesStandardHardFloorFormula()
    {
        var recommended = DustCleaningCalculator.CalculateRecommendedDustWeight(TestMode.HardFloor, 280f);
        var result = DustCleaningCalculator.Calculate(
            TestMode.HardFloor,
            9.80f,
            50.00f,
            50.98f,
            280f,
            1f);

        Assert.Equal(9.80f, recommended, precision: 2);
        Assert.Equal(9.80f, result.InitialDustWeight, precision: 2);
        Assert.Equal(0.98f, result.FinalDustWeight, precision: 2);
        Assert.Equal(8.82f, result.EffectiveDustWeight, precision: 2);
        Assert.Equal(90.00f, result.DustAbilityPercent, precision: 2);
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
    public void EnergyCalculator_MatchesStandardWhPerSquareMeterFormula()
    {
        var calculator = new CarpetCleaningEnergyCalculator();
        var carpetResult = calculator.Calculate(0.28d, [100d, 200d], TestMode.Carpet);

        Assert.Equal(150d, carpetResult.AverageEffectivePower, precision: 2);
        Assert.Equal(714.29d, carpetResult.TotalCleaningTimeFor10SquareMeters, precision: 2);
        Assert.Equal(29.76d, carpetResult.EnergyConsumptionFor10SquareMeters, precision: 2);
        Assert.Equal(2.98d, carpetResult.EnergyConsumptionFor1SquareMeter, precision: 2);
        Assert.Equal(107142.86d, carpetResult.EnergyConsumptionFor10SquareMetersWs, precision: 2);
        Assert.Equal(10714.29d, carpetResult.EnergyConsumptionFor1SquareMeterWs, precision: 2);

        var hardFloorResult = calculator.Calculate(0.28d, [100d, 200d], TestMode.HardFloor);
        Assert.Equal(142.86d, hardFloorResult.TotalCleaningTimeFor10SquareMeters, precision: 2);
        Assert.Equal(5.95d, hardFloorResult.EnergyConsumptionFor10SquareMeters, precision: 2);
        Assert.Equal(0.60d, hardFloorResult.EnergyConsumptionFor1SquareMeter, precision: 2);
    }

    [Fact]
    public void FloorCreviceDensityAndSpeedAndMultiTrial_FollowIndustryStandardRules()
    {
        var (validDensity, isValid) = DustCleaningCalculator.EvaluateFloorCreviceDustDensity(31.5f, 1f);
        Assert.Equal(0.0315d, validDensity, precision: 4);
        Assert.True(isValid);

        var (_, tooHigh) = DustCleaningCalculator.EvaluateFloorCreviceDustDensity(40f, 1f);
        Assert.False(tooHigh);

        // GB/T 38048.2-2021 5.1.6 硬地板：3 次极差 <= 3 个百分点 -> KB(3) 评定完成
        var hardFloorOk = StandardMultiTrialEvaluator.Evaluate(TestMode.HardFloor, [91.0, 92.0, 91.5]);
        Assert.True(hardFloorOk.IsComplete);
        Assert.False(hardFloorOk.RequiresAdditionalTrials);
        Assert.Equal(91.50d, hardFloorOk.AverageAbilityPercent, precision: 2);
        Assert.Contains("KB(3)", hardFloorOk.SummaryText);
        Assert.Contains("5.1.6", hardFloorOk.SummaryText);

        // 新版阈值统一为 3 个百分点：均值 >= 90% 时不再按 0.3*(100-均值) 加严
        var highMeanWithinSpread = StandardMultiTrialEvaluator.Evaluate(TestMode.HardFloor, [95.0, 96.0, 97.5]);
        Assert.True(highMeanWithinSpread.IsComplete);
        Assert.Equal(3, highMeanWithinSpread.TrialCount);
        Assert.Equal(96.17d, highMeanWithinSpread.AverageAbilityPercent, precision: 2);

        // 5.1.6 硬地板：3 次极差 > 3 个百分点 -> 追加 2 次取 KB(5)
        var hardFloorNeedsMore = StandardMultiTrialEvaluator.Evaluate(TestMode.HardFloor, [88.0, 92.0, 94.0]);
        Assert.False(hardFloorNeedsMore.IsComplete);
        Assert.True(hardFloorNeedsMore.RequiresAdditionalTrials);
        Assert.Equal(5, hardFloorNeedsMore.RequiredTrialCount);
        Assert.Equal(3.0d, hardFloorNeedsMore.AllowedSpreadPercent);

        var hardFloorFive = StandardMultiTrialEvaluator.Evaluate(TestMode.HardFloor, [88.0, 92.0, 94.0, 91.0, 90.0]);
        Assert.True(hardFloorFive.IsComplete);
        Assert.Equal(91.00d, hardFloorFive.AverageAbilityPercent, precision: 2);
        Assert.Contains("KB(5)", hardFloorFive.SummaryText);

        // 5.2.3 地板缝：2 次独立试验均值 Kcr(2)
        var creviceEval = StandardMultiTrialEvaluator.Evaluate(TestMode.FloorCrevice, [120.0, 124.0]);
        Assert.True(creviceEval.IsComplete);
        Assert.Equal(122.00d, creviceEval.AverageAbilityPercent, precision: 2);
        Assert.Contains("Kcr(2)", creviceEval.SummaryText);

        // 5.3.7 地毯：3 个清洁周期差值 <= 3 个百分点 -> KT(3)
        var carpetOk = StandardMultiTrialEvaluator.Evaluate(TestMode.Carpet, [45.0, 47.0, 46.0]);
        Assert.True(carpetOk.IsComplete);
        Assert.Equal(46.00d, carpetOk.AverageAbilityPercent, precision: 2);
        Assert.Contains("KT(3)", carpetOk.SummaryText);
        Assert.Contains("5.3.7", carpetOk.SummaryText);

        // 5.3.7 地毯：标准示例 45%、47%、49% 差值 4% > 3% -> 追加 2 个周期取 KT(5)
        var carpetNeedsMore = StandardMultiTrialEvaluator.Evaluate(TestMode.Carpet, [45.0, 47.0, 49.0]);
        Assert.False(carpetNeedsMore.IsComplete);
        Assert.True(carpetNeedsMore.RequiresAdditionalTrials);
        Assert.Equal(5, carpetNeedsMore.RequiredTrialCount);
        Assert.Contains("KT(5)", carpetNeedsMore.SummaryText);

        var carpetFive = StandardMultiTrialEvaluator.Evaluate(TestMode.Carpet, [45.0, 47.0, 49.0, 48.0, 46.0]);
        Assert.True(carpetFive.IsComplete);
        Assert.Equal(47.00d, carpetFive.AverageAbilityPercent, precision: 2);
        Assert.Contains("KT(5)", carpetFive.SummaryText);

        // 0.50 +- 0.02 m/s travel speed check (100 mm -> 350 mm in 500 ms = 0.50 m/s)
        var t0 = DateTime.Now;
        var speedSamples = new List<MeasurementSample>
        {
            new(1, t0, 0, 1, 100, 10f, 220f, 5f, 100f, 1, 0, 0f, 20, 500),
            new(2, t0.AddMilliseconds(500), 500, 1, 350, 10f, 220f, 5f, 200f, 1, 500, 0f, 20, 500)
        };
        var speed = CarpetCleaningEnergyCalculator.CalculateMeasuredSpeedMetersPerSecond(speedSamples);
        Assert.NotNull(speed);
        Assert.Equal(0.500d, speed!.Value, precision: 3);
        Assert.True(CarpetCleaningEnergyCalculator.IsWithinStandardSpeedTolerance(speed.Value));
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

    [Theory]
    [InlineData("S   199.974g \r", 199.974f)]
    [InlineData("U   100.250g \r", 100.250f)]
    [InlineData("S   -  12.500g \r", -12.500f)]
    public void SerialScaleReader_ParsesD07StabilityResponse(string raw, float expected)
    {
        var parsed = SerialScaleReader.ParseWeight(raw);
        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed.Value, precision: 3);
    }

    [Fact]
    public async Task ExcelExport_WritesHardFloorResultsAndLabels()
    {
        var summary = new TestSessionSummary(
            Id: 2,
            SessionName: "硬地板验证",
            StartTime: new DateTime(2026, 12, 10, 10, 0, 0),
            EndTime: new DateTime(2026, 12, 10, 10, 0, 2),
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
            DustWeight: 9.80f,
            BinEmptyWeight: 50.00f,
            BinAfterWeight: 50.98f,
            TestMode: TestMode.HardFloor,
            BrushWidthMillimeters: 280f,
            CreviceLengthMeters: 1f);
        var samples = new List<MeasurementSample>
        {
            new(1, summary.StartTime, 0, 1, 50, 120f, 220f, 8f, 100f, StartPosition: 20, EndPosition: 500),
            new(2, summary.StartTime.AddMilliseconds(100), 100, 1, 100, 121f, 220f, 8f, 200f, StartPosition: 20, EndPosition: 500)
        };
        var outputPath = Path.Combine(_tempDir, "hard-floor.xlsx");

        await new DataExportService().ExportToExcelAsync(outputPath, summary, samples);

        using var workbook = new XLWorkbook(outputPath);
        Assert.Equal(2, workbook.Worksheets.Count);
        var worksheet = workbook.Worksheet("38048.2测试记录");
        Assert.Equal("GB/T 38048.2-2021", worksheet.Cell("R5").GetString());
        Assert.Equal("吸灰器吸灰能力测试", worksheet.Cell("D8").GetString());
        Assert.Equal("硬地板吸灰能力：", worksheet.Cell("B48").GetString());
        Assert.Equal("地刷宽度（mm）", worksheet.Cell("B49").GetString());
        Assert.Equal("施加灰尘重量（g）", worksheet.Cell("F49").GetString());
        Assert.Equal("干布净重（g）", worksheet.Cell("J49").GetString());
        Assert.Equal("擦拭后干布重（g）", worksheet.Cell("N49").GetString());
        Assert.Equal("吸灰率（%）", worksheet.Cell("R49").GetString());
        Assert.Equal(280.00d, worksheet.Cell("D49").GetValue<double>(), precision: 2);
        Assert.Equal(9.80d, worksheet.Cell("H49").GetValue<double>(), precision: 2);
        Assert.Equal(50.00d, worksheet.Cell("L49").GetValue<double>(), precision: 2);
        Assert.Equal(50.98d, worksheet.Cell("P49").GetValue<double>(), precision: 2);
        Assert.Equal(90.00d, worksheet.Cell("T49").GetValue<double>(), precision: 2);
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
        var worksheet = workbook.Worksheet("38048.2测试记录");
        Assert.Equal("GB/T 38048.2-2021", worksheet.Cell("R5").GetString());
        Assert.Equal("地板缝吸灰能力：", worksheet.Cell("B48").GetString());
        Assert.Equal("板条净重（g）", worksheet.Cell("F49").GetString());
        Assert.Equal("板条和灰总重（g）", worksheet.Cell("J49").GetString());
        Assert.Equal("吸灰后板条重量（g）", worksheet.Cell("N49").GetString());
        Assert.Equal("除尘能力（%）", worksheet.Cell("R49").GetString());
        Assert.Equal(500.00d, worksheet.Cell("H49").GetValue<double>(), precision: 2);
        Assert.Equal(530.00d, worksheet.Cell("L49").GetValue<double>(), precision: 2);
        Assert.Equal(505.00d, worksheet.Cell("P49").GetValue<double>(), precision: 2);
        Assert.Equal(210.45d, worksheet.Cell("T49").GetValue<double>(), precision: 2);
        Assert.Equal(2.98d, worksheet.Cell("L47").GetValue<double>(), precision: 2);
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

    [Fact]
    public void SerialScaleReader_ResolvePortName_OnlyAutoSelectsWhenPortIsEmpty()
    {
        Assert.Equal("COM1", SerialScaleReader.ResolvePortName("", ["COM3", "COM1", "COM2"]));
        Assert.Equal("COM2", SerialScaleReader.ResolvePortName(" com2 ", ["COM3", "COM2"]));

        var configuredMissing = Assert.Throws<InvalidOperationException>(
            () => SerialScaleReader.ResolvePortName("COM9", ["COM1", "COM3"]));
        Assert.Contains("COM9", configuredMissing.Message);
        Assert.Contains("COM1", configuredMissing.Message);
        Assert.Contains("COM3", configuredMissing.Message);

        var noPortsConfigured = Assert.Throws<InvalidOperationException>(
            () => SerialScaleReader.ResolvePortName("COM9", []));
        Assert.Contains("COM9", noPortsConfigured.Message);

        var noPortsEmpty = Assert.Throws<InvalidOperationException>(
            () => SerialScaleReader.ResolvePortName(null, []));
        Assert.Contains("未检测到可用串口", noPortsEmpty.Message);
    }

    [Fact]
    public void ValidateSettings_EnforcesSharedRangeLimits()
    {
        DataAcquisitionService.ValidateSettings(new AcquisitionSettings());

        var invalidCases = new (string Name, Action<AcquisitionSettings> Mutate)[]
        {
            ("port too small", s => s.Port = 0),
            ("port too large", s => s.Port = 65536),
            ("slave id too small", s => s.SlaveId = 0),
            ("slave id too large", s => s.SlaveId = 248),
            ("interval too small", s => s.SampleIntervalMs = 19),
            ("interval too large", s => s.SampleIntervalMs = 60001),
            ("brush width at 20", s => s.BrushWidthMillimeters = 20f),
            ("brush width too large", s => s.BrushWidthMillimeters = 2001f),
            ("crevice length zero", s => s.CreviceLengthMeters = 0f),
            ("crevice length too large", s => s.CreviceLengthMeters = 1001f),
            ("baud rate too small", s => s.ScaleBaudRate = 1199),
            ("baud rate too large", s => s.ScaleBaudRate = 115201),
            ("scale capture too small", s => s.ScaleCaptureMilliseconds = 99),
            ("scale capture too large", s => s.ScaleCaptureMilliseconds = 10001)
        };

        foreach (var (name, mutate) in invalidCases)
        {
            var settings = new AcquisitionSettings();
            mutate(settings);
            var exception = Assert.Throws<ArgumentException>(
                () => DataAcquisitionService.ValidateSettings(settings));
            Assert.False(string.IsNullOrWhiteSpace(exception.Message), name);
        }

        var boundary = new AcquisitionSettings
        {
            Port = (int)AcquisitionLimits.PortMax,
            SlaveId = (byte)AcquisitionLimits.SlaveIdMax,
            SampleIntervalMs = (int)AcquisitionLimits.SampleIntervalMsMax,
            BrushWidthMillimeters = 2000f,
            CreviceLengthMeters = 1000f,
            ScaleBaudRate = 115200,
            ScaleCaptureMilliseconds = 10000
        };
        DataAcquisitionService.ValidateSettings(boundary);

        var minimumBoundary = new AcquisitionSettings
        {
            BrushWidthMillimeters = 20.5f,
            CreviceLengthMeters = 0.01f,
            ScaleBaudRate = 1200,
            ScaleCaptureMilliseconds = 100
        };
        DataAcquisitionService.ValidateSettings(minimumBoundary);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
