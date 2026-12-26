using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Data.Entities;

public sealed class MeasurementPointEntity
{
    public long Id { get; set; }
    public int TestSessionId { get; set; }
    public long SampleIndex { get; set; }
    public DateTime Timestamp { get; set; }
    public double ElapsedMs { get; set; }
    public int TriggerValue { get; set; }
    public double Distance { get; set; }
    public float Pressure { get; set; }
    public float Voltage { get; set; }
    public float Current { get; set; }
    public float Power { get; set; }
    public int CycleNumber { get; set; } = 1;
    public double CycleElapsedMs { get; set; }
    public float ScaleWeight { get; set; }
    public double StartPosition { get; set; }
    public double EndPosition { get; set; }
    /// <summary>施力方向：1=推力，2=拉力，0=未知（旧数据）。</summary>
    public int ForceDirection { get; set; }

    public TestSessionEntity? TestSession { get; set; }

    public MeasurementSample ToSample() => new(
        SampleIndex: SampleIndex,
        Timestamp: Timestamp,
        ElapsedMs: ElapsedMs,
        TriggerValue: TriggerValue,
        Distance: Distance,
        Pressure: Pressure,
        Voltage: Voltage,
        Current: Current,
        Power: Power,
        CycleNumber: CycleNumber,
        CycleElapsedMs: CycleElapsedMs,
        ScaleWeight: ScaleWeight,
        StartPosition: StartPosition,
        EndPosition: EndPosition,
        ForceDirection: (ForceDirection)ForceDirection);

    public static MeasurementPointEntity FromSample(int sessionId, MeasurementSample sample) => new()
    {
        TestSessionId = sessionId,
        SampleIndex = sample.SampleIndex,
        Timestamp = sample.Timestamp,
        ElapsedMs = sample.ElapsedMs,
        TriggerValue = sample.TriggerValue,
        Distance = sample.Distance,
        Pressure = sample.Pressure,
        Voltage = sample.Voltage,
        Current = sample.Current,
        Power = sample.Power,
        CycleNumber = sample.CycleNumber,
        CycleElapsedMs = sample.CycleElapsedMs,
        ScaleWeight = sample.ScaleWeight,
        StartPosition = sample.StartPosition,
        EndPosition = sample.EndPosition,
        ForceDirection = (int)sample.ForceDirection
    };
}
