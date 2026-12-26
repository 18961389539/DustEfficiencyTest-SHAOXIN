namespace DustEfficiencyTest.Core.Security;

/// <summary>当前设备的标识信息。</summary>
public sealed record DeviceIdentity(string DeviceId, string MachineGuid, string SystemVolumeSerial);
