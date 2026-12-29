using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Tests;

public sealed class PositionValueFormatTests
{
    [Theory]
    [InlineData(-1d, 0, 0d)]
    [InlineData(-0.4d, 0, 0d)]
    [InlineData(-1234d, 2, 0d)]
    [InlineData(-0.004d, 2, 0d)]
    [InlineData(double.NegativeInfinity, 2, 0d)]
    public void FromRaw_ClampsNegativePositionToZero(double raw, int decimalPlaces, double expected)
    {
        Assert.Equal(expected, PositionValueFormat.FromRaw(raw, decimalPlaces));
    }

    [Theory]
    [InlineData(0d, 2, 0d)]
    [InlineData(2000d, 2, 20d)]
    [InlineData(123456d, 3, 123.456d)]
    [InlineData(50d, 0, 50d)]
    public void FromRaw_KeepsNonNegativePositionScaled(double raw, int decimalPlaces, double expected)
    {
        Assert.Equal(expected, PositionValueFormat.FromRaw(raw, decimalPlaces));
    }
}
