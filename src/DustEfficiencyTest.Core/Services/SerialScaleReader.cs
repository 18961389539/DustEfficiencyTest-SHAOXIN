using System.Globalization;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;

namespace DustEfficiencyTest.Core.Services;

public sealed partial class SerialScaleReader : IScaleReader
{
    // 岛津/KERN 等支持指令应答的天平：发送 ASCII "D07"（不带结束符）单次输出带稳定标志的重量，
    // 应答形如 "S   199.974g \r"（S=稳定，U=不稳定）。
    private const string QueryCommand = "D07";
    private static readonly byte[] QueryCommandBytes = Encoding.ASCII.GetBytes(QueryCommand);
    private const int PollInitialDelayMilliseconds = 400;
    // 距上一次收到应答至少静默这么久再发起下一次轮询，避免查询指令重叠把电子秤拖慢。
    private const int PollIntervalMilliseconds = 300;
    // 显式读取时等待应答的时间窗口；电子秤正常应答约 100~350 ms，避免 250 ms 时过早重发。
    private const int QueryRetryIntervalMilliseconds = 400;
    // 已有读取请求在等待应答时，先给它一段宽限时间，避免立刻重发造成指令排队。
    private const int InFlightQueryGraceMilliseconds = 200;
    // 轮询查询迟迟没有应答（设备掉线或丢帧）时允许重新发起轮询。
    private const int PollResponseTimeoutMilliseconds = 1000;
    // 主动读取超时但后台轮询刚拿到过重量时，允许回退到这份较新的缓存值（电子秤静置称重场景足够准确）。
    private const int CachedWeightFreshnessMilliseconds = 1500;
    private const int UnterminatedFlushMilliseconds = 250;
    private const int MaxReceiveBufferLength = 4096;
    private const int MaxUnterminatedFrameLength = 128;

    private readonly object _sync = new();
    private readonly object _writeSync = new();
    private readonly StringBuilder _receiveBuffer = new();
    private SerialPort? _serialPort;
    private float? _latestWeight;
    private TaskCompletionSource<float>? _pendingReading;
    private CancellationTokenSource? _pollCts;
    private bool _streamingMode;
    private bool _querySent;
    private DateTime _lastQueryAt = DateTime.MinValue;
    private DateTime _lastResponseAt = DateTime.MinValue;
    private DateTime _lastDataReceivedAt = DateTime.MinValue;
    private DateTime _lastWeightAt = DateTime.MinValue;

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

        var resolvedPortName = ResolvePortName(portName, GetAvailablePortNames());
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
                _streamingMode = false;
                _querySent = false;
                _lastQueryAt = DateTime.MinValue;
                _lastResponseAt = DateTime.MinValue;
                _lastDataReceivedAt = DateTime.MinValue;
                _lastWeightAt = DateTime.MinValue;
                var pollCts = new CancellationTokenSource();
                _pollCts = pollCts;
                _ = Task.Run(() => PollLoopAsync(serialPort, pollCts));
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

        cancellationToken.ThrowIfCancellationRequested();

        SerialPort port;
        TaskCompletionSource<float> waiter;
        bool commandMode;
        bool pollQueryInFlight;
        lock (_sync)
        {
            port = _serialPort ?? throw new InvalidOperationException(
                "电子秤串口未连接，请检查串口和波特率配置。");
            if (!port.IsOpen)
            {
                throw new InvalidOperationException("电子秤串口未连接，请检查串口和波特率配置。");
            }

            if (_streamingMode && _latestWeight is float latestWeight)
            {
                return latestWeight;
            }

            commandMode = !_streamingMode;
            // 后台轮询可能刚发过 D07 且还在等应答；此时先等这条应答，避免重复指令排队拖慢响应。
            pollQueryInFlight = commandMode && _querySent &&
                                _lastResponseAt < _lastQueryAt &&
                                (DateTime.UtcNow - _lastQueryAt).TotalMilliseconds < PollResponseTimeoutMilliseconds;
            waiter = new TaskCompletionSource<float>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingReading = waiter;
        }

        try
        {
            if (!commandMode)
            {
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
            }

            // 指令应答模式：发送 D07 后在等待期内定时重发（天平首次应答可能较慢）。
            // 重发间隔需大于电子秤正常应答耗时，否则会在上一帧应答返回前重复发送，造成指令排队。
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var nextSendAtMs = pollQueryInFlight ? InFlightQueryGraceMilliseconds : 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var elapsedMs = (int)stopwatch.ElapsedMilliseconds;
                var remainingMs = captureMilliseconds - elapsedMs;
                if (remainingMs <= 0)
                {
                    break;
                }

                if (elapsedMs >= nextSendAtMs)
                {
                    SendQuery(port);
                    nextSendAtMs = (int)stopwatch.ElapsedMilliseconds + QueryRetryIntervalMilliseconds;
                }

                var waitMs = Math.Min(
                    Math.Max(1, nextSendAtMs - (int)stopwatch.ElapsedMilliseconds),
                    remainingMs);
                try
                {
                    return await waiter.Task
                        .WaitAsync(TimeSpan.FromMilliseconds(waitMs), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // 本次等待窗口内无应答，继续在剩余时间内重发 D07。
                }
            }

            // 主动读取超时：如果后台轮询刚刚读到过重量，返回这份缓存值，避免电子秤忙时偶发误报失败。
            float? freshCachedWeight = null;
            lock (_sync)
            {
                if (_latestWeight is float latestWeight &&
                    _lastWeightAt != DateTime.MinValue &&
                    (DateTime.UtcNow - _lastWeightAt).TotalMilliseconds <= CachedWeightFreshnessMilliseconds)
                {
                    freshCachedWeight = latestWeight;
                }
            }

            if (freshCachedWeight is float fallbackWeight)
            {
                return fallbackWeight;
            }

            throw new TimeoutException(
                $"在 {captureMilliseconds} ms 内未收到有效的电子秤重量数据，可在设置中适当增大“单次读取超时”。");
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

        List<float> weights;
        lock (_sync)
        {
            _lastDataReceivedAt = DateTime.UtcNow;
            _lastResponseAt = _lastDataReceivedAt;
            _receiveBuffer.Append(incoming);
            if (_receiveBuffer.Length > MaxReceiveBufferLength)
            {
                _receiveBuffer.Remove(0, _receiveBuffer.Length - (MaxReceiveBufferLength / 2));
            }

            weights = ExtractCompleteFrameWeightsLocked();
        }

        PublishWeights(weights);
    }

    private List<float> ExtractCompleteFrameWeightsLocked()
    {
        var weights = new List<float>();
        var text = _receiveBuffer.ToString();
        var consumed = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n' or ';')
            {
                TryAddWeightFromSegment(text.AsSpan(consumed, i - consumed), weights);
                consumed = i + 1;
            }
        }

        if (consumed > 0)
        {
            _receiveBuffer.Remove(0, consumed);
        }

        // 对没有任何结束符的协议：缓冲过长时按整段解析，避免数据一直滞留。
        if (_receiveBuffer.Length > MaxUnterminatedFrameLength)
        {
            TryAddWeightFromSegment(_receiveBuffer.ToString().AsSpan(), weights);
            _receiveBuffer.Clear();
        }

        return weights;
    }

    private static void TryAddWeightFromSegment(ReadOnlySpan<char> segment, List<float> weights)
    {
        var trimmed = segment.Trim().ToString();
        if (trimmed.Length == 0)
        {
            return;
        }

        if (ParseWeight(trimmed) is float weight)
        {
            weights.Add(weight);
        }
    }

    private void FlushUnterminatedBuffer()
    {
        List<float> weights = [];
        lock (_sync)
        {
            if (_receiveBuffer.Length == 0)
            {
                return;
            }

            TryAddWeightFromSegment(_receiveBuffer.ToString().AsSpan(), weights);
            _receiveBuffer.Clear();
            _lastDataReceivedAt = DateTime.UtcNow;
        }

        PublishWeights(weights);
    }

    private void PublishWeights(IReadOnlyList<float> weights)
    {
        if (weights.Count == 0)
        {
            return;
        }

        var lastWeight = weights[^1];
        TaskCompletionSource<float>? pendingReading;
        string portName;
        lock (_sync)
        {
            // 在从未发送过查询指令前就收到数据，说明该秤是连续输出型，保持被动接收、不主动发 D07。
            if (!_querySent)
            {
                _streamingMode = true;
            }

            _latestWeight = lastWeight;
            _lastWeightAt = DateTime.UtcNow;
            pendingReading = _pendingReading;
            _pendingReading = null;
            portName = _serialPort?.PortName ?? string.Empty;
        }

        var receivedAt = DateTime.Now;
        pendingReading?.TrySetResult(lastWeight);
        foreach (var weight in weights)
        {
            WeightReceived?.Invoke(
                this,
                new ScaleWeightReceivedEventArgs(weight, receivedAt, portName));
        }
    }

    private void SendQuery(SerialPort port)
    {
        lock (_writeSync)
        {
            lock (_sync)
            {
                if (!ReferenceEquals(_serialPort, port) || !port.IsOpen)
                {
                    throw new InvalidOperationException("电子秤串口连接已关闭。");
                }

                _querySent = true;
                _lastQueryAt = DateTime.UtcNow;
            }

            try
            {
                port.Write(QueryCommandBytes, 0, QueryCommandBytes.Length);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
            {
                throw new InvalidOperationException($"向电子秤发送读取指令失败: {ex.Message}", ex);
            }
        }
    }

    private async Task PollLoopAsync(SerialPort port, CancellationTokenSource pollCts)
    {
        var token = pollCts.Token;
        try
        {
            var delayMs = PollInitialDelayMilliseconds;
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                delayMs = PollIntervalMilliseconds;

                bool shouldQuery = false;
                bool shouldFlush = false;
                lock (_sync)
                {
                    if (!ReferenceEquals(_serialPort, port) || !port.IsOpen)
                    {
                        break;
                    }

                    var now = DateTime.UtcNow;
                    shouldFlush = _receiveBuffer.Length > 0 &&
                                  (now - _lastDataReceivedAt).TotalMilliseconds >= UnterminatedFlushMilliseconds;
                    // 一帧应答返回后需静默 PollIntervalMilliseconds 再发下一次查询，避免指令重叠；
                    // 若查询长时间无任何应答（丢帧/设备异常），超过 PollResponseTimeoutMilliseconds 后允许重新轮询。
                    var awaitingResponse = _querySent && _lastResponseAt < _lastQueryAt;
                    var responseOverdue = awaitingResponse &&
                                          (now - _lastQueryAt).TotalMilliseconds >= PollResponseTimeoutMilliseconds;
                    var quietEnough = _lastResponseAt == DateTime.MinValue
                        ? (!_querySent || (now - _lastQueryAt).TotalMilliseconds >= PollIntervalMilliseconds)
                        : (now - _lastResponseAt).TotalMilliseconds >= PollIntervalMilliseconds;
                    shouldQuery = !_streamingMode &&
                                  _pendingReading is null &&
                                  ((!awaitingResponse && quietEnough) || responseOverdue);
                }

                if (shouldFlush)
                {
                    FlushUnterminatedBuffer();
                }

                if (shouldQuery)
                {
                    try
                    {
                        SendQuery(port);
                    }
                    catch (InvalidOperationException)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            pollCts.Dispose();
        }
    }

    private void DisconnectCore()
    {
        SerialPort? serialPort;
        TaskCompletionSource<float>? pendingReading;
        CancellationTokenSource? pollCts;
        lock (_sync)
        {
            serialPort = _serialPort;
            _serialPort = null;
            _latestWeight = null;
            _receiveBuffer.Clear();
            pendingReading = _pendingReading;
            _pendingReading = null;
            pollCts = _pollCts;
            _pollCts = null;
            _streamingMode = false;
            _querySent = false;
            _lastQueryAt = DateTime.MinValue;
            _lastResponseAt = DateTime.MinValue;
            _lastDataReceivedAt = DateTime.MinValue;
            _lastWeightAt = DateTime.MinValue;
        }

        pendingReading?.TrySetException(
            new InvalidOperationException("电子秤串口连接已关闭。"));

        if (pollCts is not null)
        {
            try
            {
                pollCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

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

    /// <summary>
    /// 枚举当前系统中可用的串口名称（已排序、去重）；枚举失败时返回空数组。
    /// </summary>
    public static string[] GetAvailablePortNames()
    {
        try
        {
            return SerialPort.GetPortNames()
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    public static string ResolvePortName(string? configuredPortName) =>
        ResolvePortName(configuredPortName, GetAvailablePortNames());

    /// <summary>
    /// 解析实际要打开的串口：只有未指定串口时才自动选择首个可用串口；
    /// 明确指定了串口但该串口不存在时直接报错，避免静默连接到其他设备。
    /// </summary>
    public static string ResolvePortName(
        string? configuredPortName,
        IReadOnlyCollection<string> availablePorts)
    {
        ArgumentNullException.ThrowIfNull(availablePorts);

        var normalizedAvailablePorts = availablePorts
            .Where(port => !string.IsNullOrWhiteSpace(port))
            .Select(port => port.Trim())
            .OrderBy(port => port, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var normalizedPortName = configuredPortName?.Trim();

        if (!string.IsNullOrWhiteSpace(normalizedPortName))
        {
            return normalizedAvailablePorts.FirstOrDefault(
                       port => string.Equals(port, normalizedPortName, StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException(BuildPortUnavailableMessage(
                       normalizedPortName,
                       normalizedAvailablePorts));
        }

        if (normalizedAvailablePorts.Length == 0)
        {
            throw new InvalidOperationException("未检测到可用串口，请先连接电子秤并确认驱动已安装。");
        }

        return normalizedAvailablePorts[0];
    }

    private static string BuildPortUnavailableMessage(
        string configuredPortName,
        IReadOnlyCollection<string> availablePorts)
    {
        if (availablePorts.Count == 0)
        {
            return $"配置的串口 {configuredPortName} 不可用，且当前未检测到任何可用串口。请检查电子秤连接后在设置中刷新串口列表。";
        }

        return $"配置的串口 {configuredPortName} 不存在或不可用。当前可用串口：{string.Join("、", availablePorts)}。请检查设备连接，或在设置中重新选择串口。";
    }

    public ValueTask DisposeAsync()
    {
        DisconnectCore();
        return ValueTask.CompletedTask;
    }

    // 天平应答 "199.974g" 这类数字紧贴单位的格式时，数字与 g 之间没有单词边界，
    // 因此改为要求 g 前面不是字母，同时仍排除 "kg" 这类单位。
    [GeneratedRegex(@"(?<![A-Za-z])g\b", RegexOptions.IgnoreCase)]
    private static partial Regex GramTokenRegex();

    [GeneratedRegex(@"[-+]?\s*\d+(\.\d+)?")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"[-+]?\d+(\.\d+)?")]
    private static partial Regex GenericNumberRegex();
}
