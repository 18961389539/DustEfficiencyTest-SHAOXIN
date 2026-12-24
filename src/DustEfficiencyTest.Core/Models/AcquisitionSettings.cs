namespace DustEfficiencyTest.Core.Models;

public sealed class AcquisitionSettings
{
    /// <summary>
    /// 配置 JSON 的格式版本；导入时高于当前程序支持的版本会被拒绝。
    /// </summary>
    public int ProfileVersion { get; set; } = AcquisitionLimits.CurrentProfileVersion;

    public string IpAddress { get; set; } = "192.168.6.6";
    public int Port { get; set; } = 502;
    public byte SlaveId { get; set; } = 1;
    public XinjePlcSeries PlcSeries { get; set; } = XinjePlcSeries.XD_XL;
    public ByteOrder32 ByteOrder { get; set; } = ByteOrder32.CDAB;
    public int SampleIntervalMs { get; set; } = 100;

    public string CycleCountAddress { get; set; } = "D3000";
    public PlcDataType CycleCountDataType { get; set; } = PlcDataType.UInt32;

    public string TriggerAddress { get; set; } = "D3002";
    public PlcDataType TriggerDataType { get; set; } = PlcDataType.Int32;
    public int TriggerStartValue { get; set; } = 1;
    public int TriggerStopValue { get; set; } = 0;

    public string DistanceAddress { get; set; } = "D3004";
    public PlcDataType DistanceDataType { get; set; } = PlcDataType.Int32;

    public string PressureAddress { get; set; } = "D3006";
    public PlcDataType PressureDataType { get; set; } = PlcDataType.Float32;

    public string VoltageAddress { get; set; } = "D3008";
    public PlcDataType VoltageDataType { get; set; } = PlcDataType.Float32;

    public string CurrentAddress { get; set; } = "D3010";
    public PlcDataType CurrentDataType { get; set; } = PlcDataType.Float32;

    public string PowerAddress { get; set; } = "D3012";
    public PlcDataType PowerDataType { get; set; } = PlcDataType.Float32;

    // Retained for SQLite schema compatibility; electronic scale data now comes only from the serial port.
    public string ScaleAddress { get; set; } = "D3014";
    public PlcDataType ScaleDataType { get; set; } = PlcDataType.Float32;

    public string StartPositionAddress { get; set; } = "D3016";
    public PlcDataType StartPositionDataType { get; set; } = PlcDataType.Int32;

    public string EndPositionAddress { get; set; } = "D3018";
    public PlcDataType EndPositionDataType { get; set; } = PlcDataType.Int32;

    // Retained for SQLite schema compatibility; these PLC addresses are no longer used for weighing.
    public string DustWeightAddress { get; set; } = string.Empty;
    public PlcDataType DustWeightDataType { get; set; } = PlcDataType.Float32;

    public string BinEmptyWeightAddress { get; set; } = string.Empty;
    public PlcDataType BinEmptyWeightDataType { get; set; } = PlcDataType.Float32;

    public string BinAfterWeightAddress { get; set; } = string.Empty;
    public PlcDataType BinAfterWeightDataType { get; set; } = PlcDataType.Float32;

    public TestMode TestMode { get; set; } = TestMode.Carpet;
    public float BrushWidthMillimeters { get; set; } = 280f;
    public float CreviceLengthMeters { get; set; } = 1f;

    public string ScalePortName { get; set; } = "COM2";
    public int ScaleBaudRate { get; set; } = 9600;
    public int ScaleCaptureMilliseconds { get; set; } = 500;

    public string ReportOutputDirectory { get; set; } = ReportOutputDefaults.DefaultDirectory;
    public string ReportTemplateFileName { get; set; } = "Report.xlsx";
    public bool OpenReportAfterExport { get; set; } = true;

    public bool UseSimulator { get; set; }

    public AcquisitionSettings Clone() => (AcquisitionSettings)MemberwiseClone();
}
