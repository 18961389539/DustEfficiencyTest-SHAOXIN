using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Modbus;

public sealed record ModbusAddressMapping(
    string OriginalAddress,
    string ElementPrefix,
    int ElementIndex,
    ModbusRegisterArea Area,
    byte FunctionCode,
    ushort ModbusAddress,
    int ModbusOneBasedAddress,
    string HexAddress,
    XinjePlcSeries PlcSeries)
{
    public string DisplaySummary =>
        $"FC{FunctionCode:D2} | 0x{ModbusAddress:X4} ({ModbusAddress}) | Modicon {ModbusOneBasedAddress}";
}
