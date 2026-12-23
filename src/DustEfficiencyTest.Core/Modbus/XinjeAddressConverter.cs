using System.Globalization;
using System.Text.RegularExpressions;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Modbus;

/// <summary>
/// Converts Xinje (信捷) PLC soft-element addresses (e.g. D500, D400, D4, M10, X10, Y20, HD0)
/// into Modbus protocol addresses and function codes.
/// </summary>
public static partial class XinjeAddressConverter
{
    [GeneratedRegex(@"^(?<prefix>[A-Za-z]+)(?<index>[0-9]+)$", RegexOptions.Compiled)]
    private static partial Regex SoftElementRegex();

    [GeneratedRegex(@"^0[xX](?<hex>[0-9A-Fa-f]+)$", RegexOptions.Compiled)]
    private static partial Regex HexHoldingRegex();

    [GeneratedRegex(@"^4[xX](?<num>[0-9]{1,5})$", RegexOptions.Compiled)]
    private static partial Regex ModiconHoldingRegex();

    public static ushort GetRegisterCount(PlcDataType dataType) => dataType switch
    {
        PlcDataType.Int16 => 1,
        PlcDataType.UInt16 => 1,
        PlcDataType.Int32 => 2,
        PlcDataType.UInt32 => 2,
        PlcDataType.Float32 => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, null)
    };

    public static ModbusAddressMapping Convert(string address, XinjePlcSeries series = XinjePlcSeries.XD_XL)
    {
        if (!TryConvert(address, series, out var mapping, out var error) || mapping is null)
        {
            throw new ArgumentException(error ?? $"无效的信捷PLC地址: {address}", nameof(address));
        }

        return mapping;
    }

    public static ModbusAddressMapping Convert(string address, XinjePlcSeries series, PlcDataType dataType)
    {
        if (!TryConvert(address, series, dataType, out var mapping, out var error) || mapping is null)
        {
            throw new ArgumentException(error ?? $"无效的信捷PLC地址: {address}", nameof(address));
        }

        return mapping;
    }

    public static bool TryConvert(
        string? address,
        XinjePlcSeries series,
        out ModbusAddressMapping? mapping,
        out string? error) =>
        TryConvertCore(address, series, registerCount: 1, dataType: null, out mapping, out error);

    public static bool TryConvert(
        string? address,
        XinjePlcSeries series,
        PlcDataType dataType,
        out ModbusAddressMapping? mapping,
        out string? error) =>
        TryConvertCore(address, series, GetRegisterCount(dataType), dataType, out mapping, out error);

    private static bool TryConvertCore(
        string? address,
        XinjePlcSeries series,
        int registerCount,
        PlcDataType? dataType,
        out ModbusAddressMapping? mapping,
        out string? error)
    {
        mapping = null;
        error = null;

        if (string.IsNullOrWhiteSpace(address))
        {
            error = "PLC地址不能为空。";
            return false;
        }

        var trimmed = address.Trim();

        // Direct hex Modbus holding register override, e.g. 0x01F4
        var hexMatch = HexHoldingRegex().Match(trimmed);
        if (hexMatch.Success)
        {
            if (!ushort.TryParse(hexMatch.Groups["hex"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexAddr))
            {
                error = $"十六进制Modbus地址超出范围 (0x0000~0xFFFF): {trimmed}";
                return false;
            }

            if (hexAddr + registerCount - 1 > ushort.MaxValue)
            {
                var maxStart = ushort.MaxValue - registerCount + 1;
                var typeLabel = dataType is null ? $"{registerCount} 个寄存器" : $"{dataType} 类型（连续 {registerCount} 个寄存器）";
                error = $"{trimmed} 使用 {typeLabel} 超出 Modbus 保持寄存器范围 (0x0000~0xFFFF)，最大可用起始地址为 0x{maxStart:X4}。";
                return false;
            }

            mapping = new ModbusAddressMapping(
                OriginalAddress: trimmed.ToUpperInvariant(),
                ElementPrefix: "REG",
                ElementIndex: hexAddr,
                Area: ModbusRegisterArea.HoldingRegister,
                FunctionCode: 3,
                ModbusAddress: hexAddr,
                ModbusOneBasedAddress: 400001 + hexAddr,
                HexAddress: $"0x{hexAddr:X4}",
                PlcSeries: series);
            return true;
        }

        // Direct Modicon 4x holding register override, e.g. 4x00501 or 4x501
        var modiconMatch = ModiconHoldingRegex().Match(trimmed);
        if (modiconMatch.Success)
        {
            if (!int.TryParse(modiconMatch.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var oneBased) ||
                oneBased < 1 || oneBased > 65536)
            {
                error = $"Modicon 4x地址超出范围 (4x00001~4x65536): {trimmed}";
                return false;
            }

            var zeroBased = (ushort)(oneBased - 1);
            if (zeroBased + registerCount - 1 > ushort.MaxValue)
            {
                var maxStart = 65536 - registerCount + 1;
                var typeLabel = dataType is null ? $"{registerCount} 个寄存器" : $"{dataType} 类型（连续 {registerCount} 个寄存器）";
                error = $"{trimmed} 使用 {typeLabel} 超出 Modbus 保持寄存器范围 (4x00001~4x65536)，最大可用起始地址为 4x{maxStart:D5}。";
                return false;
            }

            mapping = new ModbusAddressMapping(
                OriginalAddress: trimmed,
                ElementPrefix: "4x",
                ElementIndex: oneBased,
                Area: ModbusRegisterArea.HoldingRegister,
                FunctionCode: 3,
                ModbusAddress: zeroBased,
                ModbusOneBasedAddress: 400000 + oneBased,
                HexAddress: $"0x{zeroBased:X4}",
                PlcSeries: series);
            return true;
        }

        var match = SoftElementRegex().Match(trimmed);
        if (!match.Success)
        {
            error = $"无法识别的信捷PLC地址格式“{trimmed}”，示例: D500、D400、D4、HD0、M10。";
            return false;
        }

        var prefix = match.Groups["prefix"].Value.ToUpperInvariant();
        var indexText = match.Groups["index"].Value;

        return series == XinjePlcSeries.XD_XL
            ? TryMapXdXl(trimmed.ToUpperInvariant(), prefix, indexText, registerCount, dataType, out mapping, out error)
            : TryMapXc(trimmed.ToUpperInvariant(), prefix, indexText, registerCount, dataType, out mapping, out error);
    }

    private static bool TryMapXdXl(
        string original,
        string prefix,
        string indexText,
        int registerCount,
        PlcDataType? dataType,
        out ModbusAddressMapping? mapping,
        out string? error)
    {
        mapping = null;
        error = null;

        switch (prefix)
        {
            case "D":
                return TryBuildRegister(original, prefix, indexText, 0, 19999, 0x0000, XinjePlcSeries.XD_XL, registerCount, dataType, out mapping, out error);
            case "SD":
                return TryBuildRegister(original, prefix, indexText, 0, 4095, 0x5000, XinjePlcSeries.XD_XL, registerCount, dataType, out mapping, out error);
            case "TD":
                return TryBuildRegister(original, prefix, indexText, 0, 4095, 0x6000, XinjePlcSeries.XD_XL, registerCount, dataType, out mapping, out error);
            case "CD":
                return TryBuildRegister(original, prefix, indexText, 0, 4095, 0x7000, XinjePlcSeries.XD_XL, registerCount, dataType, out mapping, out error);
            case "HD":
                return TryBuildRegister(original, prefix, indexText, 0, 6143, 0xA080, XinjePlcSeries.XD_XL, registerCount, dataType, out mapping, out error);
            case "M":
                return TryBuildCoil(original, prefix, indexText, 0, 19999, 0x0000, false, XinjePlcSeries.XD_XL, out mapping, out error);
            case "X":
                return TryBuildCoil(original, prefix, indexText, 0, 1023, 0x5000, true, XinjePlcSeries.XD_XL, out mapping, out error);
            case "Y":
                return TryBuildCoil(original, prefix, indexText, 0, 1023, 0x6000, true, XinjePlcSeries.XD_XL, out mapping, out error);
            case "S":
                return TryBuildCoil(original, prefix, indexText, 0, 4095, 0x7000, false, XinjePlcSeries.XD_XL, out mapping, out error);
            case "T":
                return TryBuildCoil(original, prefix, indexText, 0, 4095, 0x8000, false, XinjePlcSeries.XD_XL, out mapping, out error);
            case "C":
                return TryBuildCoil(original, prefix, indexText, 0, 4095, 0x9000, false, XinjePlcSeries.XD_XL, out mapping, out error);
            case "SM":
                return TryBuildCoil(original, prefix, indexText, 0, 4095, 0xA000, false, XinjePlcSeries.XD_XL, out mapping, out error);
            case "HM":
                return TryBuildCoil(original, prefix, indexText, 0, 6143, 0xC000, false, XinjePlcSeries.XD_XL, out mapping, out error);
            default:
                error = $"不支持的信捷XD/XL软元件前缀“{prefix}”。";
                return false;
        }
    }

    private static bool TryMapXc(
        string original,
        string prefix,
        string indexText,
        int registerCount,
        PlcDataType? dataType,
        out ModbusAddressMapping? mapping,
        out string? error)
    {
        mapping = null;
        error = null;

        switch (prefix)
        {
            case "D":
                return TryBuildRegister(original, prefix, indexText, 0, 7999, 0x0000, XinjePlcSeries.XC, registerCount, dataType, out mapping, out error);
            case "TD":
                return TryBuildRegister(original, prefix, indexText, 0, 1023, 0x2000, XinjePlcSeries.XC, registerCount, dataType, out mapping, out error);
            case "CD":
                return TryBuildRegister(original, prefix, indexText, 0, 1023, 0x2800, XinjePlcSeries.XC, registerCount, dataType, out mapping, out error);
            case "SD":
                return TryBuildRegister(original, prefix, indexText, 0, 2047, 0x3000, XinjePlcSeries.XC, registerCount, dataType, out mapping, out error);
            case "HD":
                return TryBuildRegister(original, prefix, indexText, 0, 1023, 0xC800, XinjePlcSeries.XC, registerCount, dataType, out mapping, out error);
            case "M":
                return TryBuildCoil(original, prefix, indexText, 0, 7999, 0x0000, false, XinjePlcSeries.XC, out mapping, out error);
            case "X":
                return TryBuildCoil(original, prefix, indexText, 0, 1023, 0x4000, true, XinjePlcSeries.XC, out mapping, out error);
            case "Y":
                return TryBuildCoil(original, prefix, indexText, 0, 1023, 0x4800, true, XinjePlcSeries.XC, out mapping, out error);
            case "S":
                return TryBuildCoil(original, prefix, indexText, 0, 1023, 0x5000, false, XinjePlcSeries.XC, out mapping, out error);
            case "T":
                return TryBuildCoil(original, prefix, indexText, 0, 1023, 0x6000, false, XinjePlcSeries.XC, out mapping, out error);
            case "C":
                return TryBuildCoil(original, prefix, indexText, 0, 1023, 0x6800, false, XinjePlcSeries.XC, out mapping, out error);
            case "SM":
                return TryBuildCoil(original, prefix, indexText, 0, 2047, 0x7000, false, XinjePlcSeries.XC, out mapping, out error);
            case "HM":
                return TryBuildCoil(original, prefix, indexText, 0, 1023, 0xC000, false, XinjePlcSeries.XC, out mapping, out error);
            default:
                error = $"不支持的信捷XC软元件前缀“{prefix}”。";
                return false;
        }
    }

    private static bool TryBuildRegister(
        string original,
        string prefix,
        string indexText,
        int min,
        int max,
        int baseOffset,
        XinjePlcSeries series,
        int registerCount,
        PlcDataType? dataType,
        out ModbusAddressMapping? mapping,
        out string? error)
    {
        mapping = null;
        error = null;

        if (!int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ||
            index < min || index > max)
        {
            error = $"{prefix}寄存器编号超出范围 ({min}~{max}): {original}";
            return false;
        }

        if (index + registerCount - 1 > max)
        {
            var maxStart = max - registerCount + 1;
            var typeLabel = dataType is null ? $"{registerCount} 个寄存器" : $"{dataType} 类型（连续 {registerCount} 个寄存器）";
            error = $"{original} 使用 {typeLabel} 超出 {prefix} 寄存器范围 ({min}~{max})，最大可用起始地址为 {prefix}{maxStart}。";
            return false;
        }

        var modbusAddr = checked((ushort)(baseOffset + index));
        mapping = new ModbusAddressMapping(
            OriginalAddress: original,
            ElementPrefix: prefix,
            ElementIndex: index,
            Area: ModbusRegisterArea.HoldingRegister,
            FunctionCode: 3,
            ModbusAddress: modbusAddr,
            ModbusOneBasedAddress: 400001 + modbusAddr,
            HexAddress: $"0x{modbusAddr:X4}",
            PlcSeries: series);
        return true;
    }

    private static bool TryBuildCoil(
        string original,
        string prefix,
        string indexText,
        int min,
        int max,
        int baseOffset,
        bool isOctal,
        XinjePlcSeries series,
        out ModbusAddressMapping? mapping,
        out string? error)
    {
        mapping = null;
        error = null;

        int index;
        if (isOctal)
        {
            if (indexText.Any(c => c is < '0' or > '7'))
            {
                error = $"{prefix}元件采用八进制编号 (0~7): {original}";
                return false;
            }

            index = System.Convert.ToInt32(indexText, 8);
        }
        else if (!int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
        {
            error = $"{prefix}元件编号格式无效: {original}";
            return false;
        }

        if (index < min || index > max)
        {
            error = $"{prefix}元件编号超出范围: {original}";
            return false;
        }

        var modbusAddr = checked((ushort)(baseOffset + index));
        mapping = new ModbusAddressMapping(
            OriginalAddress: original,
            ElementPrefix: prefix,
            ElementIndex: index,
            Area: ModbusRegisterArea.Coil,
            FunctionCode: 1,
            ModbusAddress: modbusAddr,
            ModbusOneBasedAddress: 1 + modbusAddr,
            HexAddress: $"0x{modbusAddr:X4}",
            PlcSeries: series);
        return true;
    }
}
