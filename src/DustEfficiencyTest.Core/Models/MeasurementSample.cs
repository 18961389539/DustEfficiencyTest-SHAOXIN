using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Core.Models;

public sealed record MeasurementSample(
    long SampleIndex,
    DateTime Timestamp,
    double ElapsedMs,
    int TriggerValue,
    double Distance,
    float Pressure,
    float Voltage,
    float Current,
    float Power,
    int CycleNumber = 1,
    double CycleElapsedMs = 0,
    float ScaleWeight = 0,
    double StartPosition = 0,
    double EndPosition = 0,
    ForceDirection ForceDirection = ForceDirection.Unknown)
{
    public bool IsInPositionRange => Distance > StartPosition && Distance < EndPosition;

    public string ForceDirectionText => ForceDirection.ToDisplayText();
}

public sealed record TestSessionSummary(
    int Id,
    string SessionName,
    DateTime StartTime,
    DateTime? EndTime,
    int SampleIntervalMs,
    string PlcIp,
    int PlcPort,
    string TriggerAddress,
    string DistanceAddress,
    string PressureAddress,
    string VoltageAddress,
    string CurrentAddress,
    string PowerAddress,
    int SampleCount,
    string CycleCountAddress = "D3000",
    int TargetCycleCount = 1,
    int CompletedCycleCount = 0,
    string ScaleAddress = "D3014",
    string StartPositionAddress = "D3016",
    string EndPositionAddress = "D3018",
    int PositionDecimalPlaces = 0,
    float DustWeight = 0,
    float BinEmptyWeight = 0,
    float BinAfterWeight = 0,
    TestMode TestMode = TestMode.Carpet,
    float BrushWidthMillimeters = 280f,
    float CreviceLengthMeters = 1f,
    double AshSpreadStart = 0,
    double AshSpreadEnd = 0,
    double AshPressStart = 0,
    double AshPressEnd = 0,
    int AshSpreadDecimalPlaces = 0,
    int AshPressDecimalPlaces = 0,
    int AshSpreadCount = 0,
    int AshPressCount = 0)
{
    public float InitialDustWeight => DustCleaningCalculator.Calculate(
        TestMode,
        DustWeight,
        BinEmptyWeight,
        BinAfterWeight,
        BrushWidthMillimeters,
        CreviceLengthMeters).InitialDustWeight;

    public float FinalDustWeight => DustCleaningCalculator.Calculate(
        TestMode,
        DustWeight,
        BinEmptyWeight,
        BinAfterWeight,
        BrushWidthMillimeters,
        CreviceLengthMeters).FinalDustWeight;

    public float EffectiveDustWeight => DustCleaningCalculator.Calculate(
        TestMode,
        DustWeight,
        BinEmptyWeight,
        BinAfterWeight,
        BrushWidthMillimeters,
        CreviceLengthMeters).EffectiveDustWeight;

    public float DustAbilityPercent => DustCleaningCalculator.Calculate(
        TestMode,
        DustWeight,
        BinEmptyWeight,
        BinAfterWeight,
        BrushWidthMillimeters,
        CreviceLengthMeters).DustAbilityPercent;
}
