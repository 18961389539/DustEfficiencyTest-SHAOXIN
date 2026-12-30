using System.Globalization;
using System.Text;
using System.Threading.Channels;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Storage;

namespace DustEfficiencyTest.Core.Services;

/// <summary>
/// 20 ms 原始采样留痕：每个会话写入 &lt;数据根目录&gt;/Raw/raw_&lt;会话名&gt;.csv，
/// 记录触发值、周期号、周期内时间戳、位置、功率、阻力等，用于区分软件插值与 PLC 原始值。
/// <para>
/// 写入走有界 <see cref="Channel{T}"/> + 后台批量落盘：<see cref="Append"/> 只做入队（不阻塞、不做磁盘 IO），
/// 避免 20 ms 采集/显示事件在轮询线程上同步写盘造成采样抖动。队列满或写盘失败只计数告警，绝不阻断采集。
/// </para>
/// </summary>
public sealed class RawSampleTraceRecorder : IDisposable
{
    /// <summary>待落盘样本的队列容量（约 80 秒的 20 ms 留痕）。</summary>
    internal const int QueueCapacity = 4096;

    private const int MaxBatchSize = 128;

    private const string Header =
        "Timestamp,ElapsedMs,CycleNumber,CycleElapsedMs,TriggerValue,Distance,Pressure,Voltage,Current,Power,ForceDirection,StartPosition,EndPosition";

    private readonly object _sync = new();
    private volatile Channel<MeasurementSample>? _channel;
    private string? _filePath;
    private Task? _consumerTask;
    private long _droppedCount;
    private long _writtenCount;
    private long _writeFailureCount;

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

    /// <summary>队列已满被丢弃的样本数（诊断用）。</summary>
    public long DroppedSampleCount => Interlocked.Read(ref _droppedCount);

    /// <summary>已成功落盘的样本数。</summary>
    public long WrittenSampleCount => Interlocked.Read(ref _writtenCount);

    /// <summary>写盘失败次数。</summary>
    public long WriteFailureCount => Interlocked.Read(ref _writeFailureCount);

    /// <summary>开始（或续写）指定会话的原始采样文件；同一会话重复调用不会关闭已有文件。</summary>
    public string Start(string sessionName, string dataRootDirectory)
    {
        var directory = Path.Combine(dataRootDirectory, "Raw");
        var safeName = SanitizeFileName(sessionName);
        var path = Path.Combine(directory, $"raw_{safeName}.csv");

        lock (_sync)
        {
            if (_channel is not null && string.Equals(_filePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
        }

        // 切换到新会话前先收尾旧文件（有界等待后台刷新，确保旧数据落盘后再打开新文件）。
        Stop();

        lock (_sync)
        {
            Directory.CreateDirectory(directory);
            var isNewFile = !File.Exists(path) || new FileInfo(path).Length == 0;
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (isNewFile)
            {
                // 表头同步写入并刷新，后续数据行全部交给后台消费者。
                writer.WriteLine(Header);
                writer.Flush();
            }

            var channel = Channel.CreateBounded<MeasurementSample>(new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });
            _channel = channel;
            _filePath = path;
            _consumerTask = Task.Run(() => ConsumeAsync(channel.Reader, writer));
            return path;
        }
    }

    /// <summary>
    /// 非阻塞入队一条 20 ms 原始样本。可在采集线程高频调用：不做磁盘 IO，也不等待锁。
    /// </summary>
    public void Append(MeasurementSample sample)
    {
        var channel = _channel;
        if (channel is null)
        {
            return;
        }

        try
        {
            if (channel.Writer.TryWrite(sample))
            {
                return;
            }
        }
        catch (ChannelClosedException)
        {
        }

        // 队列已满（磁盘慢于采集）或会话恰好关闭：只计数，不阻塞采集。
        if (Interlocked.Increment(ref _droppedCount) == 1)
        {
            AppFileLog.Warning("RAW", "原始采样留痕队列已满，后续样本将被丢弃并计数（不阻塞采集）。");
        }
    }

    /// <summary>结束当前留痕文件：完成入队并等待后台消费者刷新落盘（最多等待 2 秒）。</summary>
    public void Stop()
    {
        Channel<MeasurementSample>? channel;
        Task? consumer;
        lock (_sync)
        {
            channel = _channel;
            consumer = _consumerTask;
            _channel = null;
            _consumerTask = null;
            _filePath = null;
        }

        channel?.Writer.TryComplete();
        if (consumer is null)
        {
            return;
        }

        try
        {
            consumer.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 后台消费者异常已在其内部记录，这里只保证不向上冒泡。
        }
    }

    private async Task ConsumeAsync(ChannelReader<MeasurementSample> reader, StreamWriter writer)
    {
        var buffer = new StringBuilder(MaxBatchSize * 160);
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                buffer.Clear();
                var batchCount = 0;
                while (batchCount < MaxBatchSize && reader.TryRead(out var sample))
                {
                    AppendLine(buffer, sample);
                    batchCount++;
                }

                if (batchCount == 0)
                {
                    continue;
                }

                try
                {
                    await writer.WriteAsync(buffer.ToString()).ConfigureAwait(false);
                    await writer.FlushAsync().ConfigureAwait(false);
                    Interlocked.Add(ref _writtenCount, batchCount);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    if (Interlocked.Increment(ref _writeFailureCount) == 1)
                    {
                        AppFileLog.Warning("RAW", $"原始采样留痕写入失败（后续失败仅计数）: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppFileLog.Warning("RAW", $"原始采样留痕后台写入异常: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try
            {
                writer.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }

    private static void AppendLine(StringBuilder sb, MeasurementSample sample)
    {
        sb.Append(sample.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.ElapsedMs.ToString("F1", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.CycleNumber.ToString(CultureInfo.InvariantCulture))
            .Append(',').Append(sample.CycleElapsedMs.ToString("F1", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.TriggerValue.ToString(CultureInfo.InvariantCulture))
            .Append(',').Append(sample.Distance.ToString("F2", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.Pressure.ToString("F3", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.Voltage.ToString("F2", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.Current.ToString("F3", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.Power.ToString("F3", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.ForceDirection.ToString())
            .Append(',').Append(sample.StartPosition.ToString("F2", CultureInfo.InvariantCulture))
            .Append(',').Append(sample.EndPosition.ToString("F2", CultureInfo.InvariantCulture))
            .AppendLine();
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
