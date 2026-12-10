using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

public sealed class CarpetCleaningEnergyResult
{
    public double AverageEffectivePower { get; init; }
    public double EnergyConsumptionFor10SquareMeters { get; init; }
    public double EnergyConsumptionFor1SquareMeter { get; init; }
    public double EnergyConsumptionFor10SquareMetersWs { get; init; }
    public double EnergyConsumptionFor1SquareMeterWs { get; init; }
    public double TotalCleaningTimeFor10SquareMeters { get; init; }
    public double SpecificCleaningTime { get; init; }
}

public sealed class CarpetCleaningEnergyCalculator
{
    public const double StandardStrokeSpeedMetersPerSecond = 0.50;
    public const double StandardSpeedToleranceMetersPerSecond = 0.02;
    private const double CleaningAreaSquareMeters = 10.0;
    private const double SecondsPerHour = 3600.0;

    public CarpetCleaningEnergyResult Calculate(
        double cleaningHeadWidthMeters,
        IReadOnlyCollection<double> powerMeasurementsPerStroke,
        TestMode mode = TestMode.Carpet)
    {
        if (cleaningHeadWidthMeters <= 0d)
        {
            throw new ArgumentException("吸头宽度必须大于 0。", nameof(cleaningHeadWidthMeters));
        }

        if (powerMeasurementsPerStroke is null || powerMeasurementsPerStroke.Count == 0)
        {
            throw new ArgumentException("功率测量值列表不能为空。", nameof(powerMeasurementsPerStroke));
        }

        // Standard stroke passes over the 10 m² reference area:
        // Hard floor (5.1): 1 double stroke = 2 passes -> 20 / B
        // Floor crevice (5.2) & Carpet (5.3): 5 double strokes = 10 passes -> 100 / B
        var passMultiplier = mode == TestMode.HardFloor ? 2d : 10d;
        var averagePower = powerMeasurementsPerStroke.Average();
        var cleaningDistance = CleaningAreaSquareMeters * passMultiplier / cleaningHeadWidthMeters;
        var totalCleaningTime = cleaningDistance / StandardStrokeSpeedMetersPerSecond;
        var energyWsFor10SquareMeters = averagePower * totalCleaningTime;
        var energyWhFor10SquareMeters = energyWsFor10SquareMeters / SecondsPerHour;

        return new CarpetCleaningEnergyResult
        {
            AverageEffectivePower = Math.Round(averagePower, 2),
            EnergyConsumptionFor10SquareMeters = Math.Round(energyWhFor10SquareMeters, 2),
            EnergyConsumptionFor1SquareMeter = Math.Round(energyWhFor10SquareMeters / CleaningAreaSquareMeters, 2),
            EnergyConsumptionFor10SquareMetersWs = Math.Round(energyWsFor10SquareMeters, 2),
            EnergyConsumptionFor1SquareMeterWs = Math.Round(energyWsFor10SquareMeters / CleaningAreaSquareMeters, 2),
            TotalCleaningTimeFor10SquareMeters = Math.Round(totalCleaningTime, 2),
            SpecificCleaningTime = Math.Round(
                (passMultiplier / StandardStrokeSpeedMetersPerSecond) / cleaningHeadWidthMeters,
                2)
        };
    }

    public static double CalculateTimeWeightedAveragePower(IReadOnlyList<MeasurementSample> samples)
    {
        if (samples is null || samples.Count == 0)
        {
            return 0d;
        }

        var active = samples
            .Where(s => Math.Abs(s.Power) > 0.0001f)
            .OrderBy(s => s.CycleElapsedMs)
            .ToList();
        if (active.Count == 0)
        {
            return 0d;
        }

        if (active.Count == 1)
        {
            return active[0].Power;
        }

        var weightedEnergy = 0d;
        var totalDurationMs = 0d;
        for (var i = 1; i < active.Count; i++)
        {
            var dt = active[i].CycleElapsedMs - active[i - 1].CycleElapsedMs;
            if (dt > 0d)
            {
                weightedEnergy += (active[i - 1].Power + active[i].Power) * 0.5d * dt;
                totalDurationMs += dt;
            }
        }

        return totalDurationMs > 0d
            ? weightedEnergy / totalDurationMs
            : active.Average(s => (double)s.Power);
    }

    public static double? CalculateMeasuredSpeedMetersPerSecond(IReadOnlyList<MeasurementSample> samples)
    {
        if (samples is null || samples.Count < 2)
        {
            return null;
        }

        var active = samples
            .Where(s => s.IsInPositionRange)
            .OrderBy(s => s.CycleElapsedMs)
            .ToList();
        if (active.Count < 2)
        {
            return null;
        }

        var totalDistanceMm = 0d;
        var totalTimeMs = 0d;
        for (var i = 1; i < active.Count; i++)
        {
            var dt = active[i].CycleElapsedMs - active[i - 1].CycleElapsedMs;
            if (dt > 0d)
            {
                totalDistanceMm += Math.Abs(active[i].Distance - active[i - 1].Distance);
                totalTimeMs += dt;
            }
        }

        if (totalTimeMs <= 0d || totalDistanceMm <= 0d)
        {
            return null;
        }

        // mm/ms == m/s
        return Math.Round(totalDistanceMm / totalTimeMs, 3);
    }

    public static bool IsWithinStandardSpeedTolerance(double speedMetersPerSecond) =>
        Math.Abs(speedMetersPerSecond - StandardStrokeSpeedMetersPerSecond) <=
        StandardSpeedToleranceMetersPerSecond;
}
