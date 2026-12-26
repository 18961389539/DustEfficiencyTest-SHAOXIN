using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace DustEfficiencyTest.Core.Security;

/// <summary>
/// 计算与当前设备绑定的唯一标识。由 Windows 安装标识（MachineGuid）与系统盘卷序列号共同派生，
/// 两者任一变化（更换系统盘、重装系统等）都会得到不同的设备标识。
/// </summary>
public static class DeviceFingerprint
{
    private const string FingerprintVersion = "DET-DEVICE-V1";
    private const string CryptographyRegistryPath = @"SOFTWARE\Microsoft\Cryptography";
    private const string MachineGuidValueName = "MachineGuid";

    /// <summary>读取当前设备标识；读取失败时抛出 <see cref="InvalidOperationException"/>。</summary>
    public static DeviceIdentity GetCurrent()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("设备指纹仅支持 Windows 系统。");
        }

        var machineGuid = ReadMachineGuid();
        var volumeSerial = ReadSystemVolumeSerial();
        return new DeviceIdentity(Compute(machineGuid, volumeSerial), machineGuid, volumeSerial);
    }

    /// <summary>根据原始系统标识计算确定性的设备标识（格式：XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX）。</summary>
    public static string Compute(string machineGuid, string volumeSerial)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineGuid);
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeSerial);

        var canonical = $"{FingerprintVersion}|{Normalize(machineGuid)}|{Normalize(volumeSerial)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var hex = Convert.ToHexString(hash.AsSpan(0, 16));
        return string.Join('-', Enumerable.Range(0, 8).Select(index => hex.Substring(index * 4, 4)));
    }

    private static string Normalize(string value) => value.Trim().ToUpperInvariant();

    [SupportedOSPlatform("windows")]
    private static string ReadMachineGuid()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(CryptographyRegistryPath, writable: false);
            if (key?.GetValue(MachineGuidValueName) is string value && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法读取系统设备标识（MachineGuid）：{ex.Message}", ex);
        }

        throw new InvalidOperationException("无法读取系统设备标识（MachineGuid）。");
    }

    [SupportedOSPlatform("windows")]
    private static string ReadSystemVolumeSerial()
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrWhiteSpace(systemRoot))
        {
            throw new InvalidOperationException("无法确定系统盘路径。");
        }

        if (!GetVolumeInformation(systemRoot, null, 0, out var serial, out _, out _, null, 0))
        {
            var errorCode = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"无法读取系统盘卷序列号（Win32 错误码 {errorCode}）。");
        }

        return $"{serial >> 16:X4}-{serial & 0xFFFF:X4}";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(
        string rootPathName,
        StringBuilder? volumeNameBuffer,
        int volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        StringBuilder? fileSystemNameBuffer,
        int fileSystemNameSize);
}
