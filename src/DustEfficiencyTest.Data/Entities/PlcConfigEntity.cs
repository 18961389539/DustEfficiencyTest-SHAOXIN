using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Data.Entities;

public sealed class PlcConfigEntity
{
    public int Id { get; set; }
    public string IpAddress { get; set; } = "192.168.6.6";
    public int Port { get; set; } = 502;
    public byte SlaveId { get; set; } = 1;
    public XinjePlcSeries PlcSeries { get; set; } = XinjePlcSeries.XD_XL;
    public ByteOrder32 ByteOrder { get; set; } = ByteOrder32.CDAB;
    /// <summary>保留列以兼容旧 SQLite 库结构；实际采样节奏固定为 20 ms，由 <c>DataAcquisitionService.FixedSampleIntervalMs</c> 决定。</summary>
    public int SampleIntervalMs { get; set; } = 20;

    /// <summary>相邻 100 ms 网格点允许的最大位置跳变（mm），用于孤立尖峰判定。</summary>
    public double PositionSpikeThresholdMm { get; set; } = AcquisitionLimits.PositionSpikeThresholdMmDefault;

    public string TriggerAddress { get; set; } = "D3002";
    public PlcDataType TriggerDataType { get; set; } = PlcDataType.Int32;
    public int TriggerStartValue { get; set; } = 1;
    public int TriggerStopValue { get; set; } = 0;

    public string CycleCountAddress { get; set; } = "D3000";
    public PlcDataType CycleCountDataType { get; set; } = PlcDataType.UInt32;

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

    public string ScaleAddress { get; set; } = "D3014";
    public PlcDataType ScaleDataType { get; set; } = PlcDataType.Float32;

    public string StartPositionAddress { get; set; } = "D3016";
    public PlcDataType StartPositionDataType { get; set; } = PlcDataType.Int32;

    public string EndPositionAddress { get; set; } = "D3018";
    public PlcDataType EndPositionDataType { get; set; } = PlcDataType.Int32;

    public string ForceDirectionAddress { get; set; } = "D3034";
    public PlcDataType ForceDirectionDataType { get; set; } = PlcDataType.Int32;

    public string AshSpreadStartAddress { get; set; } = "D100";
    public PlcDataType AshSpreadStartDataType { get; set; } = PlcDataType.Int32;
    public string AshSpreadEndAddress { get; set; } = "D200";
    public PlcDataType AshSpreadEndDataType { get; set; } = PlcDataType.Int32;
    public string AshPressStartAddress { get; set; } = "D400";
    public PlcDataType AshPressStartDataType { get; set; } = PlcDataType.Int32;
    public string AshPressEndAddress { get; set; } = "D450";
    public PlcDataType AshPressEndDataType { get; set; } = PlcDataType.Int32;
    public string AshSpreadCountAddress { get; set; } = "D250";
    public PlcDataType AshSpreadCountDataType { get; set; } = PlcDataType.UInt32;
    public string AshPressCountAddress { get; set; } = "D500";
    public PlcDataType AshPressCountDataType { get; set; } = PlcDataType.UInt32;

    public int AshSpreadDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;
    public int AshPressDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;
    public int PositionDecimalPlaces { get; set; } = AcquisitionLimits.PositionDecimalPlacesMin;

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
    public string ReportCompanyNameChinese { get; set; } = "苏州布拉捷有限公司";
    public string ReportCompanyNameEnglish { get; set; } = "Suzhou BLG Co.,Ltd";
    public string ReportProductNumber { get; set; } = "—";
    public string ReportProductName { get; set; } = string.Empty;
    public string ReportOperator { get; set; } = "OP001";
    public string ReportTestNumberChinese { get; set; } = string.Empty;
    public string ReportTestNumberEnglish { get; set; } = string.Empty;
    public string ReportDepartmentChinese { get; set; } = "实验室";
    public string ReportDepartmentEnglish { get; set; } = "Laboratory";

    public bool UseSimulator { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    public AcquisitionSettings ToSettings() => new()
    {
        IpAddress = IpAddress,
        Port = Port,
        SlaveId = SlaveId,
        PlcSeries = PlcSeries,
        ByteOrder = ByteOrder,
        TriggerAddress = TriggerAddress,
        TriggerDataType = TriggerDataType,
        TriggerStartValue = TriggerStartValue,
        TriggerStopValue = TriggerStopValue,
        CycleCountAddress = CycleCountAddress,
        CycleCountDataType = CycleCountDataType,
        DistanceAddress = DistanceAddress,
        DistanceDataType = DistanceDataType,
        PressureAddress = PressureAddress,
        PressureDataType = PressureDataType,
        VoltageAddress = VoltageAddress,
        VoltageDataType = VoltageDataType,
        CurrentAddress = CurrentAddress,
        CurrentDataType = CurrentDataType,
        PowerAddress = PowerAddress,
        PowerDataType = PowerDataType,
        StartPositionAddress = StartPositionAddress,
        StartPositionDataType = StartPositionDataType,
        EndPositionAddress = EndPositionAddress,
        EndPositionDataType = EndPositionDataType,
        ForceDirectionAddress = ForceDirectionAddress,
        ForceDirectionDataType = ForceDirectionDataType,
        AshSpreadStartAddress = AshSpreadStartAddress,
        AshSpreadStartDataType = AshSpreadStartDataType,
        AshSpreadEndAddress = AshSpreadEndAddress,
        AshSpreadEndDataType = AshSpreadEndDataType,
        AshPressStartAddress = AshPressStartAddress,
        AshPressStartDataType = AshPressStartDataType,
        AshPressEndAddress = AshPressEndAddress,
        AshPressEndDataType = AshPressEndDataType,
        AshSpreadCountAddress = AshSpreadCountAddress,
        AshSpreadCountDataType = AshSpreadCountDataType,
        AshPressCountAddress = AshPressCountAddress,
        AshPressCountDataType = AshPressCountDataType,
        AshSpreadDecimalPlaces = AshSpreadDecimalPlaces,
        AshPressDecimalPlaces = AshPressDecimalPlaces,
        PositionDecimalPlaces = PositionDecimalPlaces,
        PositionSpikeThresholdMm = PositionSpikeThresholdMm,
        DustWeightAddress = DustWeightAddress,
        DustWeightDataType = DustWeightDataType,
        BinEmptyWeightAddress = BinEmptyWeightAddress,
        BinEmptyWeightDataType = BinEmptyWeightDataType,
        BinAfterWeightAddress = BinAfterWeightAddress,
        BinAfterWeightDataType = BinAfterWeightDataType,
        TestMode = TestMode,
        BrushWidthMillimeters = BrushWidthMillimeters,
        CreviceLengthMeters = CreviceLengthMeters,
        ScalePortName = ScalePortName,
        ScaleBaudRate = ScaleBaudRate,
        ScaleCaptureMilliseconds = ScaleCaptureMilliseconds,
        ReportOutputDirectory = ReportOutputDirectory,
        ReportTemplateFileName = ReportTemplateFileName,
        OpenReportAfterExport = OpenReportAfterExport,
        ReportCompanyNameChinese = ReportCompanyNameChinese,
        ReportCompanyNameEnglish = ReportCompanyNameEnglish,
        ReportProductNumber = ReportProductNumber,
        ReportProductName = ReportProductName,
        ReportOperator = ReportOperator,
        ReportTestNumberChinese = ReportTestNumberChinese,
        ReportTestNumberEnglish = ReportTestNumberEnglish,
        ReportDepartmentChinese = ReportDepartmentChinese,
        ReportDepartmentEnglish = ReportDepartmentEnglish,
        UseSimulator = UseSimulator
    };

    public void ApplyFrom(AcquisitionSettings settings)
    {
        IpAddress = settings.IpAddress;
        Port = settings.Port;
        SlaveId = settings.SlaveId;
        PlcSeries = settings.PlcSeries;
        ByteOrder = settings.ByteOrder;
        SampleIntervalMs = DataAcquisitionService.FixedSampleIntervalMs;
        TriggerAddress = settings.TriggerAddress;
        TriggerDataType = settings.TriggerDataType;
        TriggerStartValue = settings.TriggerStartValue;
        TriggerStopValue = settings.TriggerStopValue;
        CycleCountAddress = settings.CycleCountAddress;
        CycleCountDataType = settings.CycleCountDataType;
        DistanceAddress = settings.DistanceAddress;
        DistanceDataType = settings.DistanceDataType;
        PressureAddress = settings.PressureAddress;
        PressureDataType = settings.PressureDataType;
        VoltageAddress = settings.VoltageAddress;
        VoltageDataType = settings.VoltageDataType;
        CurrentAddress = settings.CurrentAddress;
        CurrentDataType = settings.CurrentDataType;
        PowerAddress = settings.PowerAddress;
        PowerDataType = settings.PowerDataType;
        StartPositionAddress = settings.StartPositionAddress;
        StartPositionDataType = settings.StartPositionDataType;
        EndPositionAddress = settings.EndPositionAddress;
        EndPositionDataType = settings.EndPositionDataType;
        ForceDirectionAddress = settings.ForceDirectionAddress;
        ForceDirectionDataType = settings.ForceDirectionDataType;
        AshSpreadStartAddress = settings.AshSpreadStartAddress;
        AshSpreadStartDataType = settings.AshSpreadStartDataType;
        AshSpreadEndAddress = settings.AshSpreadEndAddress;
        AshSpreadEndDataType = settings.AshSpreadEndDataType;
        AshPressStartAddress = settings.AshPressStartAddress;
        AshPressStartDataType = settings.AshPressStartDataType;
        AshPressEndAddress = settings.AshPressEndAddress;
        AshPressEndDataType = settings.AshPressEndDataType;
        AshSpreadCountAddress = settings.AshSpreadCountAddress;
        AshSpreadCountDataType = settings.AshSpreadCountDataType;
        AshPressCountAddress = settings.AshPressCountAddress;
        AshPressCountDataType = settings.AshPressCountDataType;
        AshSpreadDecimalPlaces = settings.AshSpreadDecimalPlaces;
        AshPressDecimalPlaces = settings.AshPressDecimalPlaces;
        PositionDecimalPlaces = settings.PositionDecimalPlaces;
        PositionSpikeThresholdMm = settings.PositionSpikeThresholdMm;
        DustWeightAddress = settings.DustWeightAddress;
        DustWeightDataType = settings.DustWeightDataType;
        BinEmptyWeightAddress = settings.BinEmptyWeightAddress;
        BinEmptyWeightDataType = settings.BinEmptyWeightDataType;
        BinAfterWeightAddress = settings.BinAfterWeightAddress;
        BinAfterWeightDataType = settings.BinAfterWeightDataType;
        TestMode = settings.TestMode;
        BrushWidthMillimeters = settings.BrushWidthMillimeters;
        CreviceLengthMeters = settings.CreviceLengthMeters;
        ScalePortName = settings.ScalePortName;
        ScaleBaudRate = settings.ScaleBaudRate;
        ScaleCaptureMilliseconds = settings.ScaleCaptureMilliseconds;
        ReportOutputDirectory = settings.ReportOutputDirectory;
        ReportTemplateFileName = settings.ReportTemplateFileName;
        OpenReportAfterExport = settings.OpenReportAfterExport;
        ReportCompanyNameChinese = settings.ReportCompanyNameChinese;
        ReportCompanyNameEnglish = settings.ReportCompanyNameEnglish;
        ReportProductNumber = settings.ReportProductNumber;
        ReportProductName = settings.ReportProductName;
        ReportOperator = settings.ReportOperator;
        ReportTestNumberChinese = settings.ReportTestNumberChinese;
        ReportTestNumberEnglish = settings.ReportTestNumberEnglish;
        ReportDepartmentChinese = settings.ReportDepartmentChinese;
        ReportDepartmentEnglish = settings.ReportDepartmentEnglish;
        UseSimulator = settings.UseSimulator;
        UpdatedAt = DateTime.Now;
    }
}
