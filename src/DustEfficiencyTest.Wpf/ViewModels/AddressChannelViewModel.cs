using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Wpf.ViewModels;

public sealed partial class AddressChannelViewModel : ObservableObject
{
    private readonly bool _requireHoldingRegister;
    private readonly bool _allowEmpty;
    private readonly Func<PlcChannelReadback, string>? _probeValueFormatter;
    private XinjePlcSeries _plcSeries = XinjePlcSeries.XD_XL;

    public string Label { get; }
    public string Unit { get; }
    public string RoleText { get; }
    public string MetaText
    {
        get
        {
            if (string.IsNullOrEmpty(RoleText))
            {
                return Unit;
            }

            return string.IsNullOrEmpty(Unit) ? RoleText : $"{RoleText} · {Unit}";
        }
    }
    public IReadOnlyList<PlcDataType> AvailableDataTypes { get; }

    [ObservableProperty]
    private string _addressText = string.Empty;

    [ObservableProperty]
    private PlcDataType _dataType;

    [ObservableProperty]
    private string _modbusMappingText = string.Empty;

    [ObservableProperty]
    private bool _isValid = true;

    [ObservableProperty]
    private string _validationError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDataTypeSelectable))]
    private bool _isCoilChannel;

    [ObservableProperty]
    private bool _hasProbeResult;

    [ObservableProperty]
    private bool _isProbeError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProbeButtonText))]
    private bool _isProbing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailToggleText))]
    private bool _isDetailExpanded;

    [ObservableProperty]
    private string _probeValueText = string.Empty;

    [ObservableProperty]
    private string _probeRawText = string.Empty;

    [ObservableProperty]
    private string _probeTimeText = string.Empty;

    /// <summary>试读显示小数位数（仅位置类定点通道使用）。</summary>
    [ObservableProperty]
    private int _displayDecimalPlaces = AcquisitionLimits.PositionDecimalPlacesMin;

    /// <summary>是否把整数寄存器按 10^n 缩放解释为工程值。</summary>
    [ObservableProperty]
    private bool _useFixedPointScaling;

    private PlcChannelReadback? _lastReadback;

    public bool IsDataTypeSelectable => !IsCoilChannel;

    public string ProbeButtonText => IsProbing ? "读取中…" : "试读";

    public string DetailToggleText => IsDetailExpanded ? "收起" : "详情";

    public AddressChannelViewModel(
        string label,
        string initialAddress,
        PlcDataType initialDataType,
        bool requireHoldingRegister = true,
        IReadOnlyList<PlcDataType>? availableDataTypes = null,
        bool allowEmpty = false,
        string unit = "",
        string role = "",
        Func<PlcChannelReadback, string>? probeValueFormatter = null)
    {
        Label = label;
        Unit = unit;
        RoleText = role;
        _requireHoldingRegister = requireHoldingRegister;
        _allowEmpty = allowEmpty;
        _probeValueFormatter = probeValueFormatter;
        AvailableDataTypes = availableDataTypes ?? Enum.GetValues<PlcDataType>();
        _addressText = initialAddress;
        _dataType = initialDataType;
        RefreshConversion();
    }

    public void SetProbeResult(PlcChannelReadback readback)
    {
        ArgumentNullException.ThrowIfNull(readback);
        _lastReadback = readback;
        IsProbeError = false;
        ProbeValueText = FormatProbeValue(readback);
        ProbeRawText = readback.RawRegisters;
        ProbeTimeText = DateTime.Now.ToString("HH:mm:ss");
        HasProbeResult = true;
    }

    public void SetPositionDecimalPlaces(int decimalPlaces)
    {
        UseFixedPointScaling = true;
        DisplayDecimalPlaces = PositionValueFormat.ClampDecimalPlaces(decimalPlaces);
        if (_lastReadback is not null)
        {
            ProbeValueText = FormatProbeValue(_lastReadback);
        }
    }

    partial void OnDisplayDecimalPlacesChanged(int value)
    {
        if (_lastReadback is not null)
        {
            ProbeValueText = FormatProbeValue(_lastReadback);
        }
    }

    public void SetProbeError(string message)
    {
        IsProbeError = true;
        ProbeValueText = $"失败 - {message}";
        ProbeRawText = string.Empty;
        ProbeTimeText = DateTime.Now.ToString("HH:mm:ss");
        HasProbeResult = true;
    }

    public void ClearProbeResult()
    {
        _lastReadback = null;
        IsProbeError = false;
        HasProbeResult = false;
        ProbeValueText = string.Empty;
        ProbeRawText = string.Empty;
        ProbeTimeText = string.Empty;
    }

    private string FormatProbeValue(PlcChannelReadback readback)
    {
        if (readback.IsCoil)
        {
            return readback.Value != 0 ? "ON（1）" : "OFF（0）";
        }

        if (_probeValueFormatter is not null)
        {
            return _probeValueFormatter(readback);
        }

        var valueText = DataType switch
        {
            PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int32 or PlcDataType.UInt32 =>
                UseFixedPointScaling
                    ? PositionValueFormat.Format(PositionValueFormat.FromRaw(readback.Value, DisplayDecimalPlaces), DisplayDecimalPlaces)
                    : Math.Round(readback.Value).ToString("F0", CultureInfo.InvariantCulture),
            PlcDataType.Float32 => readback.Value.ToString("F2", CultureInfo.InvariantCulture),
            _ => readback.Value.ToString("G", CultureInfo.InvariantCulture)
        };

        return string.IsNullOrEmpty(Unit) ? valueText : $"{valueText} {Unit}";
    }

    public void SetPlcSeries(XinjePlcSeries series)
    {
        _plcSeries = series;
        RefreshConversion();
    }

    partial void OnAddressTextChanged(string value) => RefreshConversion();

    partial void OnDataTypeChanged(PlcDataType value) => RefreshConversion();

    public void RefreshConversion()
    {
        if (_allowEmpty && string.IsNullOrWhiteSpace(AddressText))
        {
            IsCoilChannel = false;
            IsValid = true;
            ValidationError = string.Empty;
            ModbusMappingText = "未单独配置 PLC 地址；读取时使用电子秤串口的当前读数。";
            return;
        }

        if (!XinjeAddressConverter.TryConvert(AddressText, _plcSeries, out var mapping, out var error) || mapping is null)
        {
            IsCoilChannel = false;
            IsValid = false;
            ValidationError = error ?? "地址无效";
            ModbusMappingText = ValidationError;
            return;
        }

        IsCoilChannel = mapping.Area == ModbusRegisterArea.Coil;

        if (_requireHoldingRegister && mapping.Area != ModbusRegisterArea.HoldingRegister)
        {
            IsValid = false;
            ValidationError = "该通道需要保持寄存器地址，例如 D500；M、X、Y 等线圈地址不适用。";
            ModbusMappingText = ValidationError;
            return;
        }

        if (!IsCoilChannel && !AvailableDataTypes.Contains(DataType))
        {
            IsValid = false;
            ValidationError = $"该通道不支持 {DataType} 数据类型，仅支持：{string.Join(" / ", AvailableDataTypes)}。";
            ModbusMappingText = ValidationError;
            return;
        }

        if (!IsCoilChannel)
        {
            if (!XinjeAddressConverter.TryConvert(AddressText, _plcSeries, DataType, out mapping, out error) || mapping is null)
            {
                IsValid = false;
                ValidationError = error ?? "地址无效";
                ModbusMappingText = ValidationError;
                return;
            }
        }

        var regCount = IsCoilChannel ? 1 : XinjeAddressConverter.GetRegisterCount(DataType);
        IsValid = true;
        ValidationError = string.Empty;
        ModbusMappingText = mapping.Area switch
        {
            ModbusRegisterArea.HoldingRegister when regCount > 1 =>
                $"对应 Modbus：FC{mapping.FunctionCode:D2} · {mapping.HexAddress}～0x{mapping.ModbusAddress + regCount - 1:X4} · 连续 {regCount} 个寄存器",
            ModbusRegisterArea.Coil =>
                $"对应 Modbus：{mapping.DisplaySummary} · 线圈按位读取（固定 BOOL，不使用数据类型）",
            _ => $"对应 Modbus：{mapping.DisplaySummary}"
        };
    }
}
