using System.IO;
using System.Text;
using DustEfficiencyTest.Core.Security;

namespace DustEfficiencyTest.Wpf.Services;

internal sealed record DeviceBindingCheckResult(bool IsValid, string Message, string? CurrentDeviceId);

/// <summary>
/// 设备绑定校验：读取嵌入程序集的签名许可证，核对签名与当前设备指纹。
/// 许可证仅对签发时的设备有效，复制到其它设备运行时会校验失败。
/// </summary>
internal static class DeviceBindingGuard
{
    internal const string LicenseResourceName = "DustEfficiencyTest.Wpf.device.license";

    // 许可证校验公钥（对应私钥不随程序分发）
    internal const string PublicKeyPem =
        """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAzqTdVj33evUVzIj/VlM4
        anF5rTuHyF5vcEzqYUeJioYfZI++jx7GaopAuHFbzTsuQj3PtvFxfgv8YEE+1fTw
        OPyTFA+vKwMDAxfZE/tBmjs2erNGnVKh1c6/UX0HKjI3nldwrf5zNjl1JtBhsIXY
        TrIvxP+tVIimV5nZHIkbwAHUDrO+E+UEdvqTKMpM4j9KNQLAvteXUB/hw4tNQv0j
        K3eE1liSGAo04dnG6DvZJDuPhIIgy9ecKH1OaS2jePe9uBCKXShaIW4Hd7Sdlofe
        hOv3bEf8IEv/XH+32r5qaNJaDVZ6qHJPaplhgKwMEzFeHaVNXLtWYPBXUtz8I2S2
        0KVeZXb9kq0jVV70hHXIQZJVh975p1mQ7MkRb+9+VVe+Zy7T+I5lULLE9uV8hiQx
        /g3YrieGtxJemNLTOKEiy123NqXt0Vxup858873S9fQdot5MOrUKtKpLsSec+2Hx
        rsLNgRIupol4+MUi0FeK9E+fgp8nXJ5KjhZfvCtqQvNpAgMBAAE=
        -----END PUBLIC KEY-----
        """;

    /// <summary>校验当前设备是否持有有效授权。</summary>
    public static DeviceBindingCheckResult ValidateCurrentDevice()
    {
        string currentDeviceId;
        try
        {
            currentDeviceId = DeviceFingerprint.GetCurrent().DeviceId;
        }
        catch (Exception ex)
        {
            return new DeviceBindingCheckResult(false, $"无法读取当前设备标识：{ex.Message}", null);
        }

        var licenseText = ReadEmbeddedLicense();
        if (licenseText is null)
        {
            return new DeviceBindingCheckResult(false, "程序中缺少设备授权信息。", currentDeviceId);
        }

        var result = VerifyLicense(licenseText, currentDeviceId);
        return new DeviceBindingCheckResult(result.IsValid, result.Message, currentDeviceId);
    }

    /// <summary>用内置公钥校验许可证文本与指定设备标识是否匹配。</summary>
    internal static DeviceLicenseValidationResult VerifyLicense(string? licenseText, string? currentDeviceId) =>
        DeviceLicenseService.Verify(licenseText, PublicKeyPem, currentDeviceId);

    private static string? ReadEmbeddedLicense()
    {
        using var stream = typeof(DeviceBindingGuard).Assembly.GetManifestResourceStream(LicenseResourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
