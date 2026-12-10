namespace DustEfficiencyTest.Core.Models;

public enum XinjePlcSeries
{
    XD_XL = 0,
    XC = 1
}

public enum PlcDataType
{
    Int16 = 0,
    UInt16 = 1,
    Int32 = 2,
    UInt32 = 3,
    Float32 = 4
}

public enum ByteOrder32
{
    /// <summary>
    /// Low word first, high word second; big-endian bytes per 16-bit register (Xinje PLC default).
    /// </summary>
    CDAB = 0,

    /// <summary>
    /// High word first, low word second; big-endian bytes per 16-bit register.
    /// </summary>
    ABCD = 1,

    /// <summary>
    /// Low word first, little-endian bytes.
    /// </summary>
    DCBA = 2,

    /// <summary>
    /// High word first, byte-swapped per 16-bit register.
    /// </summary>
    BADC = 3
}

public enum ModbusRegisterArea
{
    Coil = 0,
    DiscreteInput = 1,
    HoldingRegister = 2,
    InputRegister = 3
}

public enum AcquisitionState
{
    Disconnected = 0,
    ConnectedIdle = 1,
    MonitoringTrigger = 2,
    Acquiring = 3,
    Error = 4,
    Connecting = 5
}

public enum TestMode
{
    Carpet = 0,
    FloorCrevice = 1,
    HardFloor = 2
}
