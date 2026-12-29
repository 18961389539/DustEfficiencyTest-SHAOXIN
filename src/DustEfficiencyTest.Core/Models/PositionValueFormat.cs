using System.Globalization;

namespace DustEfficiencyTest.Core.Models;

/// <summary>
/// 撒灰 / 压灰 / 吸灰三组位置通道各自使用的定点小数换算与格式化。
/// PLC 整数寄存器按 10^n 缩放解释：工程值(mm) = 原始整数 / 10^n。
/// </summary>
public static class PositionValueFormat
{
    public static int ClampDecimalPlaces(int decimalPlaces) =>
        Math.Clamp(decimalPlaces, AcquisitionLimits.PositionDecimalPlacesMin, AcquisitionLimits.PositionDecimalPlacesMax);

    public static double ScaleFactor(int decimalPlaces) =>
        Math.Pow(10d, ClampDecimalPlaces(decimalPlaces));

    public static double FromRaw(double rawValue, int decimalPlaces)
    {
        var places = ClampDecimalPlaces(decimalPlaces);
        var value = Math.Round(rawValue / ScaleFactor(places), places, MidpointRounding.AwayFromZero);
        // 位置小于 0 时统一赋值为 0。
        return value <= 0d ? 0d : value;
    }

    public static double ToRaw(double engineeringValue, int decimalPlaces) =>
        Math.Round(engineeringValue * ScaleFactor(decimalPlaces), MidpointRounding.AwayFromZero);

    public static string Format(double value, int decimalPlaces) =>
        value.ToString($"F{ClampDecimalPlaces(decimalPlaces)}", CultureInfo.InvariantCulture);
}
