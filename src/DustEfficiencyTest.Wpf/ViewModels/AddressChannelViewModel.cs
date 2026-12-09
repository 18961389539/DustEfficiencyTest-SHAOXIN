using CommunityToolkit.Mvvm.ComponentModel;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Wpf.ViewModels;

public sealed partial class AddressChannelViewModel : ObservableObject
{
    private readonly bool _requireHoldingRegister;
    private readonly bool _allowEmpty;
    private XinjePlcSeries _plcSeries = XinjePlcSeries.XD_XL;

    public string Label { get; }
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

    public AddressChannelViewModel(
        string label,
        string initialAddress,
        PlcDataType initialDataType,
        bool requireHoldingRegister = true,
        IReadOnlyList<PlcDataType>? availableDataTypes = null,
        bool allowEmpty = false)
    {
        Label = label;
        _requireHoldingRegister = requireHoldingRegister;
        _allowEmpty = allowEmpty;
        AvailableDataTypes = availableDataTypes ?? Enum.GetValues<PlcDataType>();
        _addressText = initialAddress;
        _dataType = initialDataType;
        RefreshConversion();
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
            IsValid = true;
            ValidationError = string.Empty;
            ModbusMappingText = "未单独配置 PLC 地址；读取时使用电子秤串口的当前读数。";
            return;
        }

        if (!XinjeAddressConverter.TryConvert(AddressText, _plcSeries, out var mapping, out var error) || mapping is null)
        {
            IsValid = false;
            ValidationError = error ?? "地址无效";
            ModbusMappingText = ValidationError;
            return;
        }

        if (_requireHoldingRegister && mapping.Area != ModbusRegisterArea.HoldingRegister)
        {
            IsValid = false;
            ValidationError = "该通道需要保持寄存器地址，例如 D500；M、X、Y 等线圈地址不适用。";
            ModbusMappingText = ValidationError;
            return;
        }

        var regCount = XinjeAddressConverter.GetRegisterCount(DataType);
        IsValid = true;
        ValidationError = string.Empty;
        ModbusMappingText = mapping.Area == ModbusRegisterArea.HoldingRegister && regCount > 1
            ? $"对应 Modbus：FC{mapping.FunctionCode:D2} · {mapping.HexAddress}～0x{mapping.ModbusAddress + regCount - 1:X4} · 连续 {regCount} 个寄存器"
            : $"对应 Modbus：{mapping.DisplaySummary}";
    }
}
