using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DustEfficiencyTest.Core.Security;
using DustEfficiencyTest.Wpf;
using DustEfficiencyTest.Wpf.Services;

namespace DustEfficiencyTest.Tests;

public class DeviceBindingTests
{
    [Fact]
    public void Compute_IsDeterministic_AndNormalizesInput()
    {
        var first = DeviceFingerprint.Compute("5583BC2A-82A0-4EB0-99C4-B629BBE51894", "E55C-4054");
        var second = DeviceFingerprint.Compute("  5583bc2a-82a0-4eb0-99c4-b629bbe51894  ", " e55c-4054 ");

        Assert.Equal(first, second);
        Assert.Matches(new Regex(@"^[0-9A-F]{4}(?:-[0-9A-F]{4}){7}$"), first);
    }

    [Fact]
    public void Compute_Changes_WhenMachineGuidOrVolumeSerialChanges()
    {
        var baseline = DeviceFingerprint.Compute("guid-a", "1234-ABCD");

        Assert.NotEqual(baseline, DeviceFingerprint.Compute("guid-b", "1234-ABCD"));
        Assert.NotEqual(baseline, DeviceFingerprint.Compute("guid-a", "5678-EF01"));
    }

    [Fact]
    public void GetCurrent_ReturnsStableIdentity_ConsistentWithItsComponents()
    {
        var first = DeviceFingerprint.GetCurrent();
        var second = DeviceFingerprint.GetCurrent();

        Assert.Equal(first.DeviceId, second.DeviceId);
        Assert.False(string.IsNullOrWhiteSpace(first.MachineGuid));
        Assert.False(string.IsNullOrWhiteSpace(first.SystemVolumeSerial));
        Assert.Equal(
            DeviceFingerprint.Compute(first.MachineGuid, first.SystemVolumeSerial),
            first.DeviceId);
    }

    [Fact]
    public void IssueAndVerify_AcceptsMatchingDevice_AndRejectsOtherDevices()
    {
        using var rsa = RSA.Create(2048);
        var privateKey = rsa.ExportPkcs8PrivateKeyPem();
        var publicKey = rsa.ExportSubjectPublicKeyInfoPem();

        var deviceId = DeviceFingerprint.Compute("machine-guid-test", "ABCD-1234");
        var otherDeviceId = DeviceFingerprint.Compute("machine-guid-other", "ABCD-1234");
        var issuedAt = new DateTimeOffset(2026, 12, 26, 11, 0, 0, TimeSpan.Zero);

        var licenseText = DeviceLicenseService.Issue(new DeviceLicense(deviceId, issuedAt), privateKey);

        var valid = DeviceLicenseService.Verify(licenseText, publicKey, deviceId);
        Assert.True(valid.IsValid, valid.Message);
        Assert.NotNull(valid.License);
        Assert.Equal(deviceId, valid.License.DeviceId);
        Assert.Equal(issuedAt, valid.License.IssuedUtc);

        var otherDevice = DeviceLicenseService.Verify(licenseText, publicKey, otherDeviceId);
        Assert.False(otherDevice.IsValid);
        Assert.Contains("未获得", otherDevice.Message);
    }

    [Fact]
    public void Verify_RejectsTamperedLicense_AndMalformedInput()
    {
        using var rsa = RSA.Create(2048);
        var privateKey = rsa.ExportPkcs8PrivateKeyPem();
        var publicKey = rsa.ExportSubjectPublicKeyInfoPem();

        var deviceId = DeviceFingerprint.Compute("machine-guid-test", "ABCD-1234");
        var otherDeviceId = DeviceFingerprint.Compute("machine-guid-other", "ABCD-1234");
        var licenseText = DeviceLicenseService.Issue(
            new DeviceLicense(deviceId, new DateTimeOffset(2026, 12, 26, 11, 0, 0, TimeSpan.Zero)),
            privateKey);

        var tamperedDevice = DeviceLicenseService.Verify(
            licenseText.Replace(deviceId, otherDeviceId), publicKey, otherDeviceId);
        Assert.False(tamperedDevice.IsValid);
        Assert.Contains("签名", tamperedDevice.Message);

        var tamperedSignature = licenseText[..^8] + "AAAAAAA=" + licenseText[^1..];
        Assert.False(DeviceLicenseService.Verify(tamperedSignature, publicKey, deviceId).IsValid);

        Assert.False(DeviceLicenseService.Verify(null, publicKey, deviceId).IsValid);
        Assert.False(DeviceLicenseService.Verify("not a license", publicKey, deviceId).IsValid);
        Assert.False(DeviceLicenseService.Verify(licenseText, publicKey, "invalid-id").IsValid);
    }

    [Fact]
    public void EmbeddedLicense_HasValidSignature_ForLicensedDevice()
    {
        var embeddedLicense = ReadEmbeddedLicenseText();
        Assert.NotNull(embeddedLicense);

        var licensedDeviceId = embeddedLicense!
            .Split('\n')
            .Select(line => line.Trim())
            .Single(line => line.StartsWith("deviceId=", StringComparison.Ordinal))["deviceId=".Length..];

        var signatureResult = DeviceBindingGuard.VerifyLicense(embeddedLicense, licensedDeviceId);
        Assert.True(signatureResult.IsValid, signatureResult.Message);

        // 仅在当前机器就是许可证绑定设备时要求本机校验通过；换机后本机必须被拒绝
        var currentDeviceId = DeviceFingerprint.GetCurrent().DeviceId;
        var currentResult = DeviceBindingGuard.VerifyLicense(embeddedLicense, currentDeviceId);
        Assert.Equal(
            string.Equals(licensedDeviceId, currentDeviceId, StringComparison.Ordinal),
            currentResult.IsValid);
    }

    private static string? ReadEmbeddedLicenseText()
    {
        using var stream = typeof(App).Assembly.GetManifestResourceStream(DeviceBindingGuard.LicenseResourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
