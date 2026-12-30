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

    public string StartPositionAddress { get; set; } = "D3016";
    public PlcDataType StartPositionDataType { get; set; } = PlcDataType.Int32;

    public string EndPositionAddress { get; set; } = "D3018";
    public PlcDataType EndPositionDataType { get; set; } = PlcDataType.Int32;

    /// <summary>施力方向地址（曲线区分推力/拉力：1=推力，2=拉力，默认 D3034）。</summary>
    public string ForceDirectionAddress { get; set; } = "D3034";
    public PlcDataType ForceDirectionDataType { get; set; } = PlcDataType.Int32;

    /// <summary>撒灰起点地址（报表程序信息，默认 D100）。</summary>
    public string AshSpreadStartAddress { get; set; } = "D100";
    public PlcDataType AshSpreadStartDataType { get; set; } = PlcDataType.Int32;

    /// <summary>撒灰终点地址（报表程序信息，默认 D200）。</summary>
    public string AshSpreadEndAddress { get; set; } = "D200";
    public PlcDataType AshSpreadEndDataType { get; set; } = PlcDataType.Int32;

    /// <summary>压灰起点地址（报表程序信息，默认 D400）。</summary>
    public string AshPressStartAddress { get; set; } = "D400";
    public PlcDataType AshPressStartDataType { get; set; } = PlcDataType.Int32;

    /// <summary>压灰终点地址（报表程序信息，默认 D450）。</summary>
    public string AshPressEndAddress { get; set; } = "D450";
    public PlcDataType AshPressEndDataType { get; set; } = PlcDataType.Int32;

    /// <summary>撒灰次数地址（报表程序信息，默认 D250）。</summary>
    public string AshSpreadCountAddress { get; set; } = "D250";
    public PlcDataType AshSpreadCountDataType { get; set; } = PlcDataType.UInt32;

    /// <summary>压灰次数地址（报表程序信息，默认 D500）。</summary>
    public string AshPressCountAddress { get; set; } = "D500";
    public PlcDataType AshPressCountDataType { get; set; } = PlcDataType.UInt32;

    /// <summary>撒灰起止位置的定点小数位数（0~4，独立于吸灰/压灰）。</summary>
    public int AshSpreadDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;

    /// <summary>压灰起止位置的定点小数位数（0~4，独立于吸灰/撒灰）。</summary>
    public int AshPressDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;

    /// <summary>
    /// 吸灰类位置通道的定点小数位数（0~4）：吸灰器距离、采集起始位置、采集结束位置。
    /// PLC 整数寄存器按 10^n 缩放解释为 mm，例如 2 位时 44000 表示 440.00 mm。
    /// </summary>
    public int PositionDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;

    /// <summary>
    /// 相邻 100 ms 网格点允许的最大位置跳变（mm）：某格点与左右邻点都超过该阈值判定为孤立尖峰，
    /// 中间尖峰用左右邻点重插值，轮首/轮尾尖峰剔除。默认 150 mm（正常行程约 50 mm/格）。
    /// </summary>
    public double PositionSpikeThresholdMm { get; set; } = AcquisitionLimits.PositionSpikeThresholdMmDefault;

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

    /// <summary>报表表头：公司中文名称（中/英文报表 B2 首行）。</summary>
    public string ReportCompanyNameChinese { get; set; } = "苏州布拉捷有限公司";

    /// <summary>报表表头：公司英文名称（英文报表 B2 首行）。</summary>
    public string ReportCompanyNameEnglish { get; set; } = "Suzhou BLG Co.,Ltd";

    /// <summary>报表表头：产品编号（R3）。</summary>
    public string ReportProductNumber { get; set; } = "—";

    /// <summary>报表表头：产品名称（非空时在报表表头增加「产品名称」行）。</summary>
    public string ReportProductName { get; set; } = string.Empty;

    /// <summary>报表表头：作业员（报表「测试员 / Tester」栏，R6）。</summary>
    public string ReportOperator { get; set; } = "OP001";

    /// <summary>报表表头：中文表「测试编号」（留空沿用会话名称）。</summary>
    public string ReportTestNumberChinese { get; set; } = string.Empty;

    /// <summary>报表表头：英文表「测试编号」（留空沿用会话名称）。</summary>
    public string ReportTestNumberEnglish { get; set; } = string.Empty;

    /// <summary>报表表头：中文表「测试部门」。</summary>
    public string ReportDepartmentChinese { get; set; } = "实验室";

    /// <summary>报表表头：英文表「测试部门」。</summary>
    public string ReportDepartmentEnglish { get; set; } = "Laboratory";

    public bool UseSimulator { get; set; }

    public ReportHeaderInfo ToReportHeaderInfo() => new(
        ReportCompanyNameChinese,
        ReportCompanyNameEnglish,
        ReportProductNumber,
        ReportProductName,
        ReportOperator,
        ReportTestNumberChinese,
        ReportTestNumberEnglish,
        ReportDepartmentChinese,
        ReportDepartmentEnglish);

    public AcquisitionSettings Clone() => (AcquisitionSettings)MemberwiseClone();
}
