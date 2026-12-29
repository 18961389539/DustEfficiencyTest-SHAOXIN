using System.Globalization;
using System.Text;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

/// <summary>
/// 20 ms 原始采样留痕：每个会话写入 &lt;数据根目录&gt;/Raw/raw_&lt;会话名&gt;.csv，
/// 记录触发值、周期号、周期内时间戳、位置、功率、阻力等，用于区分软件插值与 PLC 原始值。
/// </summary>
public sealed class RawSampleTraceRecorder : IDisposable
{
    private const string Header =
        "Timestamp,ElapsedMs,CycleNumber,CycleElapsedMs,TriggerValue,Distance,Pressure,Voltage,Current,Power,ForceDirection,StartPosition,EndPosition";

    private readonly object _sync = new();
    private StreamWriter? _writer;
    private string? _filePath;

    public string? CurrentFilePath
    {
        get
        {
            lock (_sync)
            {
                return _filePath;
            }
        }
    }

    /// <summary>开始（或续写）指定会话的原始采样文件；同一会话重复调用不会关闭已有文件。</summary>
    public string Start(string sessionName, string dataRootDirectory)
    {
        lock (_sync)
        {
            var directory = Path.Combine(dataRootDirectory, "Raw");
            Directory.CreateDirectory(directory);
            var safeName = SanitizeFileName(sessionName);
            var path = Path.Combine(directory, $"raw_{safeName}.csv");
            if (_writer is not null && string.Equals(_filePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }

            CloseInternal();
            var isNewFile = !File.Exists(path) || new FileInfo(path).Length == 0;
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };
            if (isNewFile)
            {
                _writer.WriteLine(Header);
            }

            _filePath = path;
            return path;
        }
    }

    public void Append(MeasurementSample sample)
    {
        lock (_sync)
        {
            var writer = _writer;
            if (writer is null)
            {
                return;
            }

            try
            {
                writer.WriteLine(string.Join(',',
                    sample.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    sample.ElapsedMs.ToString("F1", CultureInfo.InvariantCulture),
                    sample.CycleNumber.ToString(CultureInfo.InvariantCulture),
                    sample.CycleElapsedMs.ToString("F1", CultureInfo.InvariantCulture),
                    sample.TriggerValue.ToString(CultureInfo.InvariantCulture),
                    sample.Distance.ToString("F2", CultureInfo.InvariantCulture),
                    sample.Pressure.ToString("F3", CultureInfo.InvariantCulture),
                    sample.Voltage.ToString("F2", CultureInfo.InvariantCulture),
                    sample.Current.ToString("F3", CultureInfo.InvariantCulture),
                    sample.Power.ToString("F3", CultureInfo.InvariantCulture),
                    sample.ForceDirection.ToString(),
                    sample.StartPosition.ToString("F2", CultureInfo.InvariantCulture),
                    sample.EndPosition.ToString("F2", CultureInfo.InvariantCulture)));
            }
            catch
            {
                // 原始留痕失败不阻断采集。
            }
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            CloseInternal();
        }
    }

    private void CloseInternal()
    {
        try
        {
            _writer?.Dispose();
        }
        catch
        {
            // ignore
        }

        _writer = null;
        _filePath = null;
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return $"session_{DateTime.Now:yyyyMMdd_HHmmss}";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    public void Dispose() => Stop();
}
