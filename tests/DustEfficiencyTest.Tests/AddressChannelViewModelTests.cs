using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Wpf.ViewModels;

namespace DustEfficiencyTest.Tests;

public sealed class AddressChannelViewModelTests
{
    private static readonly PlcDataType[] IntegerDataTypes =
    [
        PlcDataType.Int16,
        PlcDataType.UInt16,
        PlcDataType.Int32,
        PlcDataType.UInt32
    ];

    [Fact]
    public void RefreshConversion_Rejects32BitRegisterOverflowAndRecovers()
    {
        var channel = new AddressChannelViewModel("压力实时值", "D19999", PlcDataType.Float32);

        Assert.False(channel.IsValid);
        Assert.Contains("D19998", channel.ValidationError);
        Assert.Equal(channel.ValidationError, channel.ModbusMappingText);

        channel.AddressText = "D19998";
        Assert.True(channel.IsValid);
        Assert.Contains("连续 2 个寄存器", channel.ModbusMappingText);

        channel.AddressText = "D19999";
        Assert.False(channel.IsValid);
        channel.DataType = PlcDataType.Int16;
        Assert.True(channel.IsValid);
    }

    [Fact]
    public void ProbeResult_RecordsAndClearsProbeTime()
    {
        var channel = new AddressChannelViewModel("压力实时值", "D3006", PlcDataType.Float32);
        Assert.Equal(string.Empty, channel.ProbeTimeText);

        channel.SetProbeResult(new PlcChannelReadback(12.5d, "0x4148 0x0000"));
        Assert.True(channel.HasProbeResult);
        Assert.True(TimeSpan.TryParse(channel.ProbeTimeText, out _));
        Assert.Contains("12.50", channel.ProbeValueText);

        channel.SetProbeError("串口超时");
        Assert.True(channel.IsProbeError);
        Assert.True(TimeSpan.TryParse(channel.ProbeTimeText, out _));

        channel.ClearProbeResult();
        Assert.False(channel.HasProbeResult);
        Assert.Equal(string.Empty, channel.ProbeTimeText);
    }

    [Fact]
    public void RefreshConversion_AllowsCoilTriggerAndTogglesDataTypeSelector()
    {
        var channel = new AddressChannelViewModel(
            "压力允许采集",
            "D3002",
            PlcDataType.Int32,
            requireHoldingRegister: false,
            availableDataTypes: IntegerDataTypes);

        Assert.DoesNotContain(PlcDataType.Float32, channel.AvailableDataTypes);
        Assert.True(channel.IsValid);
        Assert.False(channel.IsCoilChannel);
        Assert.True(channel.IsDataTypeSelectable);
        Assert.Contains("FC03", channel.ModbusMappingText);

        channel.AddressText = "M19999";
        Assert.True(channel.IsValid);
        Assert.True(channel.IsCoilChannel);
        Assert.False(channel.IsDataTypeSelectable);
        Assert.Contains("FC01", channel.ModbusMappingText);
        Assert.Contains("固定 BOOL", channel.ModbusMappingText);

        channel.AddressText = "X10";
        Assert.True(channel.IsValid);
        Assert.True(channel.IsCoilChannel);
        Assert.False(channel.IsDataTypeSelectable);

        channel.AddressText = "D3002";
        Assert.True(channel.IsValid);
        Assert.False(channel.IsCoilChannel);
        Assert.True(channel.IsDataTypeSelectable);
    }

    [Fact]
    public void RefreshConversion_RejectsFloat32OnIntegerOnlyChannel()
    {
        var channel = new AddressChannelViewModel(
            "吸灰器距离",
            "D3004",
            PlcDataType.Int32,
            requireHoldingRegister: true,
            availableDataTypes: IntegerDataTypes);

        Assert.True(channel.IsValid);

        channel.DataType = PlcDataType.Float32;
        Assert.False(channel.IsValid);
        Assert.Contains("不支持 Float32", channel.ValidationError);
        Assert.Contains("Int32", channel.ValidationError);

        channel.DataType = PlcDataType.Int32;
        Assert.True(channel.IsValid);
        Assert.Contains("连续 2 个寄存器", channel.ModbusMappingText);

        // 线圈触发固定 BOOL，数据类型不参与，不因历史 Float32 配置误报
        var coilTrigger = new AddressChannelViewModel(
            "压力允许采集",
            "M10",
            PlcDataType.Float32,
            requireHoldingRegister: false,
            availableDataTypes: IntegerDataTypes);
        Assert.True(coilTrigger.IsCoilChannel);
        Assert.True(coilTrigger.IsValid);
    }

    [Fact]
    public void RefreshConversion_NonTriggerChannelCoilStaysInvalid()
    {
        var channel = new AddressChannelViewModel(
            "压力实时值",
            "M10",
            PlcDataType.Float32,
            requireHoldingRegister: true);

        Assert.False(channel.IsValid);
        Assert.True(channel.IsCoilChannel);
        Assert.False(channel.IsDataTypeSelectable);
        Assert.Contains("保持寄存器", channel.ValidationError);
    }

    [Fact]
    public void SetProbeResult_FormatsRegisterValueAndClears()
    {
        var channel = new AddressChannelViewModel(
            "压力实时值", "D3006", PlcDataType.Float32, unit: "N");

        channel.SetProbeResult(new PlcChannelReadback(120.5, "0x42F1 0x0000"));

        Assert.True(channel.HasProbeResult);
        Assert.False(channel.IsProbeError);
        Assert.False(channel.IsProbing);
        Assert.False(channel.IsDetailExpanded);
        Assert.Equal("试读", channel.ProbeButtonText);
        Assert.Equal("详情", channel.DetailToggleText);
        Assert.Equal("120.50 N", channel.ProbeValueText);
        Assert.Equal("0x42F1 0x0000", channel.ProbeRawText);

        channel.IsDetailExpanded = true;
        Assert.Equal("收起", channel.DetailToggleText);

        channel.IsProbing = true;
        Assert.Equal("读取中…", channel.ProbeButtonText);

        channel.SetProbeError("读取超时");
        Assert.True(channel.HasProbeResult);
        Assert.True(channel.IsProbeError);
        Assert.Contains("失败 - 读取超时", channel.ProbeValueText);
        Assert.Equal(string.Empty, channel.ProbeRawText);

        channel.IsProbing = false;
        channel.ClearProbeResult();
        Assert.False(channel.HasProbeResult);
        Assert.False(channel.IsProbeError);
        Assert.Equal("试读", channel.ProbeButtonText);
        Assert.Equal(string.Empty, channel.ProbeValueText);
        Assert.Equal(string.Empty, channel.ProbeRawText);
    }

    [Fact]
    public void SetProbeResult_FormatsCoilTriggerAsBool()
    {
        var channel = new AddressChannelViewModel(
            "压力允许采集",
            "M10",
            PlcDataType.Int32,
            requireHoldingRegister: false,
            availableDataTypes: IntegerDataTypes);

        channel.SetProbeResult(new PlcChannelReadback(1, "线圈 ON", IsCoil: true));
        Assert.Equal("ON（1）", channel.ProbeValueText);
        Assert.Equal("线圈 ON", channel.ProbeRawText);

        channel.SetProbeResult(new PlcChannelReadback(0, "线圈 OFF", IsCoil: true));
        Assert.Equal("OFF（0）", channel.ProbeValueText);
    }

    [Fact]
    public void SetPositionDecimalPlaces_ScalesIntegerProbeAndRefreshesOnChange()
    {
        var channel = new AddressChannelViewModel(
            "吸灰器距离", "D3004", PlcDataType.Int32, availableDataTypes: IntegerDataTypes, unit: "mm");
        channel.SetPositionDecimalPlaces(0);
        channel.SetProbeResult(new PlcChannelReadback(44025, "0x0001 0x00A0"));
        Assert.Equal("44025 mm", channel.ProbeValueText);
        Assert.Equal("0x0001 0x00A0", channel.ProbeRawText);

        channel.SetPositionDecimalPlaces(2);
        Assert.Equal("440.25 mm", channel.ProbeValueText);

        channel.SetProbeResult(new PlcChannelReadback(44000, "0x0001 0x00A0"));
        Assert.Equal("440.00 mm", channel.ProbeValueText);

        channel.SetPositionDecimalPlaces(1);
        Assert.Equal("4400.0 mm", channel.ProbeValueText);

        channel.SetPositionDecimalPlaces(4);
        Assert.Equal("4.4000 mm", channel.ProbeValueText);
    }
}
