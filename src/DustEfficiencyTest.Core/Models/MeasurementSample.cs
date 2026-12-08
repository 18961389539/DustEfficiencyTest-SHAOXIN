namespace DustEfficiencyTest.Core.Models;

public sealed record MeasurementSample(
    long SampleIndex,
    DateTime Timestamp,
    double ElapsedMs,
    int TriggerValue,
    int Distance,
    float Pressure,
    float Voltage,
    float Current,
    float Power,
    int CycleNumber = 1,
    double CycleElapsedMs = 0,
    float ScaleWeight = 0,
    int StartPosition = 0,
    int EndPosition = 0)
{
    public bool IsInPositionRange => Distance > StartPosition && Distance < EndPosition;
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
    float DustWeight = 0,
    float BinEmptyWeight = 0,
    float BinAfterWeight = 0)
{
    public float EffectiveDustWeight => Math.Max(0f, BinAfterWeight - BinEmptyWeight);
    public float DustAbilityPercent => DustWeight > 0f ? (float)Math.Round(EffectiveDustWeight / DustWeight * 100f, 2) : 0f;
}
