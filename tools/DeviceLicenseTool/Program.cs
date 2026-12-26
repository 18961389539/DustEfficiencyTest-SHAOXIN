using System.Security.Cryptography;
using System.Text;
using DustEfficiencyTest.Core.Security;

namespace DeviceLicenseTool;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "device-id")
        {
            try
            {
                Console.WriteLine(DeviceFingerprint.GetCurrent().DeviceId);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"读取设备标识失败：{ex.Message}");
                return 2;
            }
        }

        if (args.Length == 3 && args[0] == "keygen")
        {
            return GenerateKeyPair(args[1], args[2]);
        }

        if (args.Length == 3 && args[0] == "issue")
        {
            return IssueLicense(args[1], args[2]);
        }

        PrintUsage();
        return 1;
    }

    private static int GenerateKeyPair(string privateKeyPath, string publicKeyPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(privateKeyPath))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(publicKeyPath))!);

        using var rsa = RSA.Create(3072);
        File.WriteAllText(privateKeyPath, rsa.ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
        File.WriteAllText(publicKeyPath, rsa.ExportSubjectPublicKeyInfoPem(), new UTF8Encoding(false));
        Console.WriteLine($"已生成私钥：{privateKeyPath}");
        Console.WriteLine($"已生成公钥：{publicKeyPath}");
        return 0;
    }

    private static int IssueLicense(string privateKeyPath, string outputPath)
    {
        try
        {
            var identity = DeviceFingerprint.GetCurrent();
            var privateKeyPem = File.ReadAllText(privateKeyPath);
            var license = new DeviceLicense(identity.DeviceId, DateTimeOffset.UtcNow);
            var text = DeviceLicenseService.Issue(license, privateKeyPem);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            File.WriteAllText(outputPath, text, new UTF8Encoding(false));
            Console.WriteLine($"已为设备 {identity.DeviceId} 签发许可证：{outputPath}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"签发许可证失败：{ex.Message}");
            return 2;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("用法：");
        Console.WriteLine("  DeviceLicenseTool device-id");
        Console.WriteLine("  DeviceLicenseTool keygen <private-key.pem> <public-key.pem>");
        Console.WriteLine("  DeviceLicenseTool issue <private-key.pem> <output-license-file>");
    }
}
