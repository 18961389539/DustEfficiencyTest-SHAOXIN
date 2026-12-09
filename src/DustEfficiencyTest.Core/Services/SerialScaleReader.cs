using System.Globalization;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;

namespace DustEfficiencyTest.Core.Services;

public sealed partial class SerialScaleReader : IScaleReader
{
    private readonly object _sync = new();
    private readonly StringBuilder _receiveBuffer = new();
    private SerialPort? _serialPort;
    private float? _latestWeight;
    private TaskCompletionSource<float>? _pendingReading;

    public bool IsConnected
    {
        get
        {
            lock (_sync)
            {
                return _serialPort?.IsOpen == true;
            }
        }
    }

    public string? ActivePortName
    {
        get
        {
            lock (_sync)
            {
                return _serialPort?.PortName;
            }
        }
    }

    public float? LatestWeight
    {
        get
        {
            lock (_sync)
            {
                return _latestWeight;
            }
        }
    }

    public event EventHandler<ScaleWeightReceivedEventArgs>? WeightReceived;
    public event EventHandler<string>? ErrorOccurred;

    public Task ConnectAsync(
        string? portName,
        int baudRate,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DisconnectCore();

        if (baudRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(baudRate), "电子秤波特率必须大于 0。");
        }

        var resolvedPortName = ResolvePortName(portName);
        var serialPort = new SerialPort(
            resolvedPortName,
            baudRate,
            Parity.None,
            8,
            StopBits.One)
        {
            Encoding = Encoding.ASCII,
            ReadTimeout = 500,
            WriteTimeout = 500,
            DtrEnable = true,
            RtsEnable = true
        };

        serialPort.DataReceived += OnDataReceived;
        try
        {
            serialPort.Open();
            lock (_sync)
            {
                _serialPort = serialPort;
                _latestWeight = null;
                _receiveBuffer.Clear();
            }
        }
        catch
        {
            serialPort.DataReceived -= OnDataReceived;
            serialPort.Dispose();
            throw;
        }

        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        DisconnectCore();
        return Task.CompletedTask;
    }

    public async Task<float> ReadWeightAsync(
        int captureMilliseconds,
        CancellationToken cancellationToken = default)
    {
        if (captureMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(captureMilliseconds),
                "电子秤采集等待时间必须大于 0。");
        }

        TaskCompletionSource<float> waiter;
        lock (_sync)
        {
            if (_serialPort?.IsOpen != true)
            {
                throw new InvalidOperationException("电子秤串口未连接，请检查串口和波特率配置。");
            }

            if (_latestWeight is float latestWeight)
            {
                return latestWeight;
            }

            waiter = new TaskCompletionSource<float>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingReading = waiter;
        }

        try
        {
            return await waiter.Task
                .WaitAsync(TimeSpan.FromMilliseconds(captureMilliseconds), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"在 {captureMilliseconds} ms 内未收到有效的电子秤重量数据。", ex);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pendingReading, waiter))
                {
                    _pendingReading = null;
                }
            }
        }
    }

    public static float? ParseWeight(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var dpuLines = raw
            .Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && GramTokenRegex().IsMatch(line))
            .ToList();

        foreach (var line in dpuLines.AsEnumerable().Reverse())
        {
            var match = NumberRegex().Match(line);
            if (match.Success &&
                float.TryParse(
                    match.Value.Replace(" ", string.Empty),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var value) &&
                float.IsFinite(value))
            {
                return value;
            }
        }

        var genericLines = Regex
            .Split(raw, "[;\r\n]+")
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        foreach (var line in genericLines.AsEnumerable().Reverse())
        {
            var match = GenericNumberRegex().Match(line);
            if (match.Success &&
                float.TryParse(
                    match.Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var value) &&
                float.IsFinite(value))
            {
                return value;
            }
        }

        return null;
    }

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        SerialPort? port;
        lock (_sync)
        {
            port = _serialPort;
        }

        if (port is null || !port.IsOpen)
        {
            return;
        }

        string incoming;
        try
        {
            incoming = port.ReadExisting();
        }
        catch (IOException ex)
        {
            ErrorOccurred?.Invoke(this, $"电子秤串口读取失败: {ex.Message}");
            return;
        }
        catch (InvalidOperationException ex)
        {
            ErrorOccurred?.Invoke(this, $"电子秤串口已不可用: {ex.Message}");
            return;
        }

        if (string.IsNullOrEmpty(incoming))
        {
            return;
        }

        float? parsed;
        lock (_sync)
        {
            _receiveBuffer.Append(incoming);
            if (_receiveBuffer.Length > 4096)
            {
                _receiveBuffer.Remove(0, _receiveBuffer.Length - 2048);
            }

            parsed = ParseWeight(_receiveBuffer.ToString());
            if (parsed is float weight)
            {
                _latestWeight = weight;
            }
        }

        if (parsed is not float parsedWeight)
        {
            return;
        }

        var receivedAt = DateTime.Now;
        var portName = port.PortName;
        TaskCompletionSource<float>? pendingReading;
        lock (_sync)
        {
            pendingReading = _pendingReading;
            if (pendingReading is not null)
            {
                _pendingReading = null;
            }
        }

        pendingReading?.TrySetResult(parsedWeight);
        WeightReceived?.Invoke(
            this,
            new ScaleWeightReceivedEventArgs(parsedWeight, receivedAt, portName));
    }

    private void DisconnectCore()
    {
        SerialPort? serialPort;
        TaskCompletionSource<float>? pendingReading;
        lock (_sync)
        {
            serialPort = _serialPort;
            _serialPort = null;
            _latestWeight = null;
            _receiveBuffer.Clear();
            pendingReading = _pendingReading;
            _pendingReading = null;
        }

        pendingReading?.TrySetException(
            new InvalidOperationException("电子秤串口连接已关闭。"));

        if (serialPort is null)
        {
            return;
        }

        serialPort.DataReceived -= OnDataReceived;
        if (serialPort.IsOpen)
        {
            serialPort.Close();
        }
        serialPort.Dispose();
    }

    private static string ResolvePortName(string? configuredPortName)
    {
        var availablePorts = SerialPort.GetPortNames();
        var normalizedPortName = configuredPortName?.Trim();
        if (!string.IsNullOrWhiteSpace(normalizedPortName) &&
            availablePorts.Contains(normalizedPortName, StringComparer.OrdinalIgnoreCase))
        {
            return normalizedPortName;
        }

        if (availablePorts.Length == 0)
        {
            throw new InvalidOperationException("未检测到串口，请先连接电子秤。");
        }

        return availablePorts.OrderBy(port => port, StringComparer.OrdinalIgnoreCase).First();
    }

    public ValueTask DisposeAsync()
    {
        DisconnectCore();
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"\bg\b", RegexOptions.IgnoreCase)]
    private static partial Regex GramTokenRegex();

    [GeneratedRegex(@"[-+]?\s*\d+(\.\d+)?")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"[-+]?\d+(\.\d+)?")]
    private static partial Regex GenericNumberRegex();
}
