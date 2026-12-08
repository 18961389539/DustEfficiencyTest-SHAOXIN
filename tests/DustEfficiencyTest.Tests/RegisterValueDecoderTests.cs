using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Tests;

public sealed class RegisterValueDecoderTests
{
    [Theory]
    [InlineData(ByteOrder32.CDAB, 123456)]
    [InlineData(ByteOrder32.ABCD, -98765)]
    [InlineData(ByteOrder32.DCBA, 0)]
    [InlineData(ByteOrder32.BADC, 500000)]
    public void EncodeAndDecodeInt32_RoundTripsAcrossAllByteOrders(ByteOrder32 order, int expected)
    {
        var (r0, r1) = RegisterValueDecoder.EncodeInt32(expected, order);
        var actual = RegisterValueDecoder.DecodeInt32(r0, r1, order);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(ByteOrder32.CDAB, 152.375f)]
    [InlineData(ByteOrder32.ABCD, 220.5f)]
    [InlineData(ByteOrder32.DCBA, 12.84f)]
    [InlineData(ByteOrder32.BADC, -45.125f)]
    public void EncodeAndDecodeFloat32_RoundTripsAcrossAllByteOrders(ByteOrder32 order, float expected)
    {
        var (r0, r1) = RegisterValueDecoder.EncodeFloat32(expected, order);
        var actual = RegisterValueDecoder.DecodeFloat32(r0, r1, order);

        Assert.Equal(expected, actual, precision: 4);
    }

    [Fact]
    public void DecodeFloat32_XinjeCdabDefault_MatchesExpectedWordOrder()
    {
        // IEEE 754 float 12.5f = 0x4148_0000 => High word 0x4148, Low word 0x0000
        // In CDAB (Xinje default): reg0 = Low word (0x0000), reg1 = High word (0x4148)
        var actual = RegisterValueDecoder.DecodeFloat32(0x0000, 0x4148, ByteOrder32.CDAB);
        Assert.Equal(12.5f, actual, precision: 4);
    }
}
