namespace DustEfficiencyTest.Core.Services;

public sealed class CarpetCleaningEnergyResult
{
    public double AverageEffectivePower { get; init; }
    public double EnergyConsumptionFor10SquareMeters { get; init; }
    public double EnergyConsumptionFor1SquareMeter { get; init; }
    public double TotalCleaningTimeFor10SquareMeters { get; init; }
    public double SpecificCleaningTime { get; init; }
}

public sealed class CarpetCleaningEnergyCalculator
{
    private const double StrokeSpeed = 0.5;
    private const double CleaningArea = 10.0;

    public CarpetCleaningEnergyResult Calculate(
        double cleaningHeadWidthMeters,
        IReadOnlyCollection<double> powerMeasurementsPerStroke)
    {
        if (cleaningHeadWidthMeters <= 0d)
        {
            throw new ArgumentException("吸头宽度必须大于 0。", nameof(cleaningHeadWidthMeters));
        }

        if (powerMeasurementsPerStroke is null || powerMeasurementsPerStroke.Count == 0)
        {
            throw new ArgumentException("功率测量值列表不能为空。", nameof(powerMeasurementsPerStroke));
        }

        var averagePower = powerMeasurementsPerStroke.Average();
        var cleaningDistance = 100d / cleaningHeadWidthMeters;
        var totalCleaningTime = cleaningDistance / StrokeSpeed;
        var energyFor10SquareMeters = averagePower * totalCleaningTime;

        return new CarpetCleaningEnergyResult
        {
            AverageEffectivePower = Math.Round(averagePower, 2),
            EnergyConsumptionFor10SquareMeters = Math.Round(energyFor10SquareMeters, 2),
            EnergyConsumptionFor1SquareMeter = Math.Round(energyFor10SquareMeters / CleaningArea, 2),
            TotalCleaningTimeFor10SquareMeters = Math.Round(totalCleaningTime, 2),
            SpecificCleaningTime = Math.Round(4d / cleaningHeadWidthMeters, 2)
        };
    }
}
