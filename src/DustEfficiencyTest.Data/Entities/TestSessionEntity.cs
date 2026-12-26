using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Data.Entities;

public sealed class TestSessionEntity
{
    public int Id { get; set; }
    public string SessionName { get; set; } = string.Empty;
    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public int SampleIntervalMs { get; set; }
    public string PlcIp { get; set; } = "192.168.6.6";
    public int PlcPort { get; set; } = 502;

    public string TriggerAddress { get; set; } = "D3002";
    public string CycleCountAddress { get; set; } = "D3000";
    public int TargetCycleCount { get; set; } = 1;
    public int CompletedCycleCount { get; set; }
    public string DistanceAddress { get; set; } = "D3004";
    public string PressureAddress { get; set; } = "D3006";
    public string VoltageAddress { get; set; } = "D3008";
    public string CurrentAddress { get; set; } = "D3010";
    public string PowerAddress { get; set; } = "D3012";
    public string ScaleAddress { get; set; } = "D3014";
    public string StartPositionAddress { get; set; } = "D3016";
    public string EndPositionAddress { get; set; } = "D3018";
    public int PositionDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;
    public double AshSpreadStartPosition { get; set; }
    public double AshSpreadEndPosition { get; set; }
    public double AshPressStartPosition { get; set; }
    public double AshPressEndPosition { get; set; }
    public int AshSpreadCount { get; set; }
    public int AshPressCount { get; set; }
    public int AshSpreadDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;
    public int AshPressDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;
    public float DustWeight { get; set; }
    public float BinEmptyWeight { get; set; }
    public float BinAfterWeight { get; set; }
    public TestMode TestMode { get; set; } = TestMode.Carpet;
    public float BrushWidthMillimeters { get; set; } = 280f;
    public float CreviceLengthMeters { get; set; } = 1f;

    public int SampleCount { get; set; }

    public ICollection<MeasurementPointEntity> Points { get; set; } = new List<MeasurementPointEntity>();

    public TestSessionSummary ToSummary() => new(
        Id: Id,
        SessionName: SessionName,
        StartTime: StartTime,
        EndTime: EndTime,
        SampleIntervalMs: SampleIntervalMs,
        PlcIp: PlcIp,
        PlcPort: PlcPort,
        TriggerAddress: TriggerAddress,
        DistanceAddress: DistanceAddress,
        PressureAddress: PressureAddress,
        VoltageAddress: VoltageAddress,
        CurrentAddress: CurrentAddress,
        PowerAddress: PowerAddress,
        SampleCount: SampleCount,
        CycleCountAddress: CycleCountAddress,
        TargetCycleCount: TargetCycleCount,
        CompletedCycleCount: CompletedCycleCount,
        ScaleAddress: ScaleAddress,
        StartPositionAddress: StartPositionAddress,
        EndPositionAddress: EndPositionAddress,
        PositionDecimalPlaces: PositionDecimalPlaces,
        AshSpreadStart: AshSpreadStartPosition,
        AshSpreadEnd: AshSpreadEndPosition,
        AshPressStart: AshPressStartPosition,
        AshPressEnd: AshPressEndPosition,
        AshSpreadDecimalPlaces: AshSpreadDecimalPlaces,
        AshPressDecimalPlaces: AshPressDecimalPlaces,
        AshSpreadCount: AshSpreadCount,
        AshPressCount: AshPressCount,
        DustWeight: DustWeight,
        BinEmptyWeight: BinEmptyWeight,
        BinAfterWeight: BinAfterWeight,
        TestMode: TestMode,
        BrushWidthMillimeters: BrushWidthMillimeters,
        CreviceLengthMeters: CreviceLengthMeters);
}
