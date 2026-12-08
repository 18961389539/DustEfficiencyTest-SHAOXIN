using System.Buffers.Binary;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Modbus;

public static class RegisterValueDecoder
{
    public static short DecodeInt16(ushort register) => unchecked((short)register);

    public static ushort DecodeUInt16(ushort register) => register;

    public static int DecodeInt32(ushort reg0, ushort reg1, ByteOrder32 byteOrder)
    {
        Span<byte> canonicalBigEndian = stackalloc byte[4];
        ArrangeToBigEndian(reg0, reg1, byteOrder, canonicalBigEndian);
        return BinaryPrimitives.ReadInt32BigEndian(canonicalBigEndian);
    }

    public static uint DecodeUInt32(ushort reg0, ushort reg1, ByteOrder32 byteOrder)
    {
        Span<byte> canonicalBigEndian = stackalloc byte[4];
        ArrangeToBigEndian(reg0, reg1, byteOrder, canonicalBigEndian);
        return BinaryPrimitives.ReadUInt32BigEndian(canonicalBigEndian);
    }

    public static float DecodeFloat32(ushort reg0, ushort reg1, ByteOrder32 byteOrder)
    {
        Span<byte> canonicalBigEndian = stackalloc byte[4];
        ArrangeToBigEndian(reg0, reg1, byteOrder, canonicalBigEndian);
        return BinaryPrimitives.ReadSingleBigEndian(canonicalBigEndian);
    }

    public static double DecodeAsDouble(ReadOnlySpan<ushort> registers, PlcDataType dataType, ByteOrder32 byteOrder)
    {
        return dataType switch
        {
            PlcDataType.Int16 => DecodeInt16(registers[0]),
            PlcDataType.UInt16 => DecodeUInt16(registers[0]),
            PlcDataType.Int32 => DecodeInt32(registers[0], registers[1], byteOrder),
            PlcDataType.UInt32 => DecodeUInt32(registers[0], registers[1], byteOrder),
            PlcDataType.Float32 => DecodeFloat32(registers[0], registers[1], byteOrder),
            _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, null)
        };
    }

    public static (ushort Reg0, ushort Reg1) EncodeInt32(int value, ByteOrder32 byteOrder)
    {
        Span<byte> be = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(be, value);
        return EncodeFromBigEndian(be, byteOrder);
    }

    public static (ushort Reg0, ushort Reg1) EncodeFloat32(float value, ByteOrder32 byteOrder)
    {
        Span<byte> be = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(be, value);
        return EncodeFromBigEndian(be, byteOrder);
    }

    private static void ArrangeToBigEndian(ushort reg0, ushort reg1, ByteOrder32 byteOrder, Span<byte> dest)
    {
        var r0Hi = (byte)(reg0 >> 8);
        var r0Lo = (byte)(reg0 & 0xFF);
        var r1Hi = (byte)(reg1 >> 8);
        var r1Lo = (byte)(reg1 & 0xFF);

        switch (byteOrder)
        {
            case ByteOrder32.ABCD:
                dest[0] = r0Hi;
                dest[1] = r0Lo;
                dest[2] = r1Hi;
                dest[3] = r1Lo;
                break;
            case ByteOrder32.CDAB:
                dest[0] = r1Hi;
                dest[1] = r1Lo;
                dest[2] = r0Hi;
                dest[3] = r0Lo;
                break;
            case ByteOrder32.BADC:
                dest[0] = r0Lo;
                dest[1] = r0Hi;
                dest[2] = r1Lo;
                dest[3] = r1Hi;
                break;
            case ByteOrder32.DCBA:
                dest[0] = r1Lo;
                dest[1] = r1Hi;
                dest[2] = r0Lo;
                dest[3] = r0Hi;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(byteOrder), byteOrder, null);
        }
    }

    private static (ushort Reg0, ushort Reg1) EncodeFromBigEndian(ReadOnlySpan<byte> be, ByteOrder32 byteOrder)
    {
        var a = be[0];
        var b = be[1];
        var c = be[2];
        var d = be[3];

        return byteOrder switch
        {
            ByteOrder32.ABCD => ((ushort)((a << 8) | b), (ushort)((c << 8) | d)),
            ByteOrder32.CDAB => ((ushort)((c << 8) | d), (ushort)((a << 8) | b)),
            ByteOrder32.BADC => ((ushort)((b << 8) | a), (ushort)((d << 8) | c)),
            ByteOrder32.DCBA => ((ushort)((d << 8) | c), (ushort)((b << 8) | a)),
            _ => throw new ArgumentOutOfRangeException(nameof(byteOrder), byteOrder, null)
        };
    }
}
