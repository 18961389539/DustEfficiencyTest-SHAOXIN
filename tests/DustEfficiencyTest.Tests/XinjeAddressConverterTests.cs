using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;

namespace DustEfficiencyTest.Tests;

public sealed class XinjeAddressConverterTests
{
    [Theory]
    [InlineData("D4", 4, 400005, "0x0004")]
    [InlineData("d400", 400, 400401, "0x0190")]
    [InlineData("D500", 500, 400501, "0x01F4")]
    [InlineData("D660", 660, 400661, "0x0294")]
    [InlineData("D662", 662, 400663, "0x0296")]
    [InlineData("D664", 664, 400665, "0x0298")]
    public void Convert_DefaultXinjeDRegisters_MapsToExpectedModbusHoldingRegisters(
        string plcAddress,
        ushort expectedModbusAddress,
        int expectedOneBased,
        string expectedHex)
    {
        var mapping = XinjeAddressConverter.Convert(plcAddress, XinjePlcSeries.XD_XL);

        Assert.Equal(ModbusRegisterArea.HoldingRegister, mapping.Area);
        Assert.Equal((byte)3, mapping.FunctionCode);
        Assert.Equal(expectedModbusAddress, mapping.ModbusAddress);
        Assert.Equal(expectedOneBased, mapping.ModbusOneBasedAddress);
        Assert.Equal(expectedHex, mapping.HexAddress);
    }

    [Fact]
    public void Convert_XinjeCoilsAndExtendedRegisters_MapsCorrectlyForSeries()
    {
        var xdHd0 = XinjeAddressConverter.Convert("HD0", XinjePlcSeries.XD_XL);
        Assert.Equal((ushort)0xA080, xdHd0.ModbusAddress);
        Assert.Equal(ModbusRegisterArea.HoldingRegister, xdHd0.Area);

        var xcHd0 = XinjeAddressConverter.Convert("HD0", XinjePlcSeries.XC);
        Assert.Equal((ushort)0xC800, xcHd0.ModbusAddress);

        var m100 = XinjeAddressConverter.Convert("M100", XinjePlcSeries.XD_XL);
        Assert.Equal(ModbusRegisterArea.Coil, m100.Area);
        Assert.Equal((byte)1, m100.FunctionCode);
        Assert.Equal((ushort)100, m100.ModbusAddress);

        // X and Y use octal addressing in Xinje PLC: X10 -> octal 10 = decimal 8
        var x10 = XinjeAddressConverter.Convert("X10", XinjePlcSeries.XD_XL);
        Assert.Equal(ModbusRegisterArea.Coil, x10.Area);
        Assert.Equal((ushort)(0x5000 + 8), x10.ModbusAddress);

        var y20 = XinjeAddressConverter.Convert("Y20", XinjePlcSeries.XD_XL);
        Assert.Equal((ushort)(0x6000 + 16), y20.ModbusAddress);
    }

    [Fact]
    public void Convert_DirectModbusOverrides_AreSupported()
    {
        var hex = XinjeAddressConverter.Convert("0x01F4");
        Assert.Equal((ushort)500, hex.ModbusAddress);

        var modicon = XinjeAddressConverter.Convert("4x00501");
        Assert.Equal((ushort)500, modicon.ModbusAddress);
    }

    [Theory]
    [InlineData("D19998", XinjePlcSeries.XD_XL, PlcDataType.Int32, true)]
    [InlineData("D19999", XinjePlcSeries.XD_XL, PlcDataType.Int32, false)]
    [InlineData("D19999", XinjePlcSeries.XD_XL, PlcDataType.UInt16, true)]
    [InlineData("D7998", XinjePlcSeries.XC, PlcDataType.Float32, true)]
    [InlineData("D7999", XinjePlcSeries.XC, PlcDataType.Float32, false)]
    [InlineData("HD6142", XinjePlcSeries.XD_XL, PlcDataType.Int32, true)]
    [InlineData("HD6143", XinjePlcSeries.XD_XL, PlcDataType.Int32, false)]
    [InlineData("0xFFFE", XinjePlcSeries.XD_XL, PlcDataType.Int32, true)]
    [InlineData("0xFFFF", XinjePlcSeries.XD_XL, PlcDataType.Int32, false)]
    [InlineData("0xFFFF", XinjePlcSeries.XD_XL, PlcDataType.UInt16, true)]
    [InlineData("4x65535", XinjePlcSeries.XD_XL, PlcDataType.Float32, true)]
    [InlineData("4x65536", XinjePlcSeries.XD_XL, PlcDataType.Float32, false)]
    public void TryConvert_WithDataType_ValidatesFullRegisterSpan(
        string address,
        XinjePlcSeries series,
        PlcDataType dataType,
        bool expectedOk)
    {
        var ok = XinjeAddressConverter.TryConvert(address, series, dataType, out var mapping, out var error);

        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.NotNull(mapping);
            Assert.True(string.IsNullOrEmpty(error));
        }
        else
        {
            Assert.Null(mapping);
            Assert.Contains("最大可用起始地址", error);
        }
    }

    [Fact]
    public void TryConvert_32BitOverflow_ReportsBoundaryAndAllowsCoilTrigger()
    {
        var ok = XinjeAddressConverter.TryConvert(
            "D19999", XinjePlcSeries.XD_XL, PlcDataType.Float32, out _, out var error);

        Assert.False(ok);
        Assert.Contains("D19999", error);
        Assert.Contains("Float32", error);
        Assert.Contains("D19998", error);

        var coilOk = XinjeAddressConverter.TryConvert(
            "M19999", XinjePlcSeries.XD_XL, PlcDataType.Int32, out var coil, out var coilError);

        Assert.True(coilOk);
        Assert.NotNull(coil);
        Assert.Equal(ModbusRegisterArea.Coil, coil.Area);
        Assert.True(string.IsNullOrEmpty(coilError));
    }

    [Fact]
    public void ValidateSettings_RejectsTypedAddressOverflow()
    {
        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1",
            PressureAddress = "D19999",
            PressureDataType = PlcDataType.Float32
        };

        var ex = Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(settings));

        Assert.Contains("D19998", ex.Message);
    }

    [Theory]
    [InlineData("trigger")]
    [InlineData("cycle")]
    [InlineData("distance")]
    [InlineData("start")]
    [InlineData("end")]
    public void ValidateSettings_RejectsFloat32OnIntegerOnlyChannels(string channel)
    {
        var settings = new AcquisitionSettings { IpAddress = "127.0.0.1" };
        switch (channel)
        {
            case "trigger":
                settings.TriggerDataType = PlcDataType.Float32;
                break;
            case "cycle":
                settings.CycleCountDataType = PlcDataType.Float32;
                break;
            case "distance":
                settings.DistanceDataType = PlcDataType.Float32;
                break;
            case "start":
                settings.StartPositionDataType = PlcDataType.Float32;
                break;
            case "end":
                settings.EndPositionDataType = PlcDataType.Float32;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(channel));
        }

        var ex = Assert.Throws<ArgumentException>(() => DataAcquisitionService.ValidateSettings(settings));

        Assert.Contains("必须为整数类型", ex.Message);
        Assert.Contains("Float32", ex.Message);
    }

    [Fact]
    public void ValidateSettings_AllowsFloatTypeOnCoilTrigger()
    {
        var settings = new AcquisitionSettings
        {
            IpAddress = "127.0.0.1",
            TriggerAddress = "M10",
            TriggerDataType = PlcDataType.Float32
        };

        DataAcquisitionService.ValidateSettings(settings);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Z100")]
    [InlineData("X18")] // invalid octal digit 8
    [InlineData("D99999")] // out of range
    [InlineData("D")]
    public void TryConvert_InvalidAddresses_ReturnsFalseWithMessage(string invalidAddress)
    {
        var ok = XinjeAddressConverter.TryConvert(invalidAddress, XinjePlcSeries.XD_XL, out var mapping, out var error);

        Assert.False(ok);
        Assert.Null(mapping);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
