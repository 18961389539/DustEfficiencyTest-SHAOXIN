using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DustEfficiencyTest.Core.Security;

/// <summary>设备许可证内容（经私钥签名后随程序分发）。</summary>
public sealed record DeviceLicense(string DeviceId, DateTimeOffset IssuedUtc);

/// <summary>设备许可证校验结果。</summary>
public sealed record DeviceLicenseValidationResult(bool IsValid, DeviceLicense? License, string Message)
{
    public static DeviceLicenseValidationResult Success(DeviceLicense license) =>
        new(true, license, "设备授权有效。");

    public static DeviceLicenseValidationResult Failure(string message) =>
        new(false, null, message);
}

/// <summary>
/// 设备许可证的签发与校验。许可证使用 RSA-PSS（SHA-256）签名，
/// 程序中仅内置公钥，无法在其它设备上伪造或改写许可证绑定设备。
/// </summary>
public static class DeviceLicenseService
{
    public const string Header = "DustEfficiencyTest-DeviceLicense-V1";
    public const string ProductName = "DustEfficiencyTest";
    private const string SignaturePrefix = "signature=";
    private const string IssuedUtcFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    private static readonly Regex DeviceIdRegex =
        new(@"^[0-9A-F]{4}(?:-[0-9A-F]{4}){7}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>为指定设备签发许可证文本。</summary>
    public static string Issue(DeviceLicense license, string privateKeyPem)
    {
        ArgumentNullException.ThrowIfNull(license);
        if (string.IsNullOrWhiteSpace(privateKeyPem))
        {
            throw new ArgumentException("签发私钥不能为空。", nameof(privateKeyPem));
        }

        if (!DeviceIdRegex.IsMatch(license.DeviceId))
        {
            throw new ArgumentException("设备标识格式无效。", nameof(license));
        }

        var payload = BuildPayload(license);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(
            Encoding.UTF8.GetBytes(payload),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pss);

        return $"{payload}\n{SignaturePrefix}{Convert.ToBase64String(signature)}\n";
    }

    /// <summary>
    /// 校验许可证签名，并确认许可证绑定的设备与当前设备一致。
    /// 对格式错误、签名被篡改、其他设备的许可证均返回失败结果而不会抛出异常。
    /// </summary>
    public static DeviceLicenseValidationResult Verify(
        string? licenseText,
        string? publicKeyPem,
        string? currentDeviceId)
    {
        if (string.IsNullOrWhiteSpace(licenseText))
        {
            return DeviceLicenseValidationResult.Failure("缺少设备授权信息。");
        }

        if (string.IsNullOrWhiteSpace(publicKeyPem))
        {
            return DeviceLicenseValidationResult.Failure("缺少设备授权公钥。");
        }

        if (string.IsNullOrWhiteSpace(currentDeviceId))
        {
            return DeviceLicenseValidationResult.Failure("无法确定当前设备标识。");
        }

        var lines = licenseText
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();

        if (lines.Length < 2 || !string.Equals(lines[0], Header, StringComparison.Ordinal))
        {
            return DeviceLicenseValidationResult.Failure("设备授权信息格式无效。");
        }

        var signatureIndex = Array.FindIndex(
            lines,
            line => line.StartsWith(SignaturePrefix, StringComparison.Ordinal));
        if (signatureIndex < 0 || signatureIndex != lines.Length - 1)
        {
            return DeviceLicenseValidationResult.Failure("设备授权信息缺少有效签名。");
        }

        var payloadText = string.Join("\n", lines.Take(signatureIndex));
        var signatureText = lines[signatureIndex][SignaturePrefix.Length..];
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureText);
        }
        catch (FormatException)
        {
            return DeviceLicenseValidationResult.Failure("设备授权签名格式无效。");
        }

        bool signatureValid;
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            signatureValid = rsa.VerifyData(
                Encoding.UTF8.GetBytes(payloadText),
                signature,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pss);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return DeviceLicenseValidationResult.Failure("设备授权签名校验失败。");
        }

        if (!signatureValid)
        {
            return DeviceLicenseValidationResult.Failure("设备授权签名无效，授权信息可能已被篡改。");
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines.Skip(1).Take(signatureIndex - 1))
        {
            var separatorIndex = line.IndexOf('=');
            if (separatorIndex <= 0 || !fields.TryAdd(line[..separatorIndex], line[(separatorIndex + 1)..]))
            {
                return DeviceLicenseValidationResult.Failure("设备授权信息格式无效。");
            }
        }

        if (!fields.TryGetValue("product", out var product) ||
            !string.Equals(product, ProductName, StringComparison.Ordinal))
        {
            return DeviceLicenseValidationResult.Failure("设备授权信息不属于本程序。");
        }

        if (!fields.TryGetValue("deviceId", out var deviceId) || !DeviceIdRegex.IsMatch(deviceId))
        {
            return DeviceLicenseValidationResult.Failure("设备授权信息中的设备标识无效。");
        }

        if (!fields.TryGetValue("issuedUtc", out var issuedText) ||
            !DateTimeOffset.TryParseExact(
                issuedText,
                IssuedUtcFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var issuedUtc))
        {
            return DeviceLicenseValidationResult.Failure("设备授权信息中的签发时间无效。");
        }

        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(deviceId),
                Encoding.UTF8.GetBytes(currentDeviceId)))
        {
            return DeviceLicenseValidationResult.Failure("当前设备未获得本程序的运行授权。");
        }

        return DeviceLicenseValidationResult.Success(new DeviceLicense(deviceId, issuedUtc));
    }

    private static string BuildPayload(DeviceLicense license)
    {
        var issuedUtc = license.IssuedUtc
            .ToUniversalTime()
            .ToString(IssuedUtcFormat, CultureInfo.InvariantCulture);
        return $"{Header}\nproduct={ProductName}\ndeviceId={license.DeviceId}\nissuedUtc={issuedUtc}";
    }
}
