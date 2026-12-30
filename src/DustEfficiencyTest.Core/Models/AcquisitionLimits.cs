namespace DustEfficiencyTest.Core.Models;

/// <summary>
/// 设置项的合法范围与配置版本常量，供 Core 校验与 WPF 控件 Min/Max 共用，避免两处范围不一致。
/// </summary>
public static class AcquisitionLimits
{
    public const int CurrentProfileVersion = 1;

    public const double PortMin = 1d;
    public const double PortMax = 65535d;

    public const double SlaveIdMin = 1d;
    public const double SlaveIdMax = 247d;

    public const double SampleIntervalMsMin = 20d;
    public const double SampleIntervalMsMax = 60000d;

    /// <summary>相邻 100 ms 网格点允许的最大位置跳变（mm），超过视为孤立尖峰。</summary>
    public const double PositionSpikeThresholdMmMin = 10d;
    public const double PositionSpikeThresholdMmMax = 2000d;
    public const double PositionSpikeThresholdMmDefault = 150d;

    public const double BrushWidthMillimetersMin = 20d;
    public const double BrushWidthMillimetersMax = 2000d;

    public const double CreviceLengthMetersMin = 0d;
    public const double CreviceLengthMetersMax = 1000d;

    public const double ScaleBaudRateMin = 1200d;
    public const double ScaleBaudRateMax = 115200d;

    public const double ScaleCaptureMillisecondsMin = 100d;
    public const double ScaleCaptureMillisecondsMax = 10000d;

    /// <summary>
    /// 单组位置通道的定点小数位数（原始整数 = 工程值 × 10^n）；撒灰、压灰、吸灰各自独立设置。
    /// </summary>
    public const int PositionDecimalPlacesMin = 0;
    public const int PositionDecimalPlacesMax = 4;
}
