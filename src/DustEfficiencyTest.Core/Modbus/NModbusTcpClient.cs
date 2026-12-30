using System.Net.Sockets;
using NModbus;

namespace DustEfficiencyTest.Core.Modbus;

/// <summary>
/// 基于 NModbus 的 Modbus TCP 客户端。
/// 20 ms 轮询节奏下，单次读取的超时必须远小于轮询周期：默认 300 ms 超时、传输层不做重试，
/// 失败后的重试/退避由采集层按“瞬时故障”策略统一处理，避免一次丢包把轮询卡死数秒。
/// </summary>
public sealed class NModbusTcpClient : IPlcClient
{
    /// <summary>单次 Modbus 读写的默认超时（毫秒）；连接建立超时单独为 5 秒。</summary>
    public const int DefaultIoTimeoutMilliseconds = 300;

    private const int ConnectTimeoutMilliseconds = 5000;

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly ModbusFactory _factory = new();
    private readonly int _ioTimeoutMilliseconds;
    private TcpClient? _tcpClient;
    private IModbusMaster? _master;

    public NModbusTcpClient()
        : this(DefaultIoTimeoutMilliseconds)
    {
    }

    public NModbusTcpClient(int ioTimeoutMilliseconds)
    {
        if (ioTimeoutMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ioTimeoutMilliseconds), "Modbus 读写超时必须大于 0 ms。");
        }

        _ioTimeoutMilliseconds = ioTimeoutMilliseconds;
    }

    /// <summary>
    /// 是否处于可用连接状态。除 <see cref="TcpClient.Connected"/> 外，额外检查套接字是否已被对端关闭：
    /// <c>Connected</c> 只反映上一次 IO 的结果，远端正常断开（FIN）后若没有新的写入不会立即变 false（半开连接）。
    /// </summary>
    public bool IsConnected
    {
        get
        {
            if (_tcpClient is not { Connected: true } || _master is null)
            {
                return false;
            }

            try
            {
                var socket = _tcpClient.Client;
                if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                {
                    return false;
                }

                return true;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    public async Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CloseInternal();

            var tcp = new TcpClient
            {
                ReceiveTimeout = _ioTimeoutMilliseconds,
                SendTimeout = _ioTimeoutMilliseconds,
                NoDelay = true
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ConnectTimeoutMilliseconds);
            await tcp.ConnectAsync(ipAddress, port, timeoutCts.Token).ConfigureAwait(false);

            _tcpClient = tcp;
            _master = _factory.CreateMaster(tcp);
            _master.Transport.ReadTimeout = _ioTimeoutMilliseconds;
            _master.Transport.WriteTimeout = _ioTimeoutMilliseconds;
            // 传输层不做隐式重试：超时/失败立即上抛，由采集层决定是否重试及是否判定断线。
            _master.Transport.Retries = 0;
        }
        catch
        {
            CloseInternal();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _ioLock.WaitAsync().ConfigureAwait(false);
        try
        {
            CloseInternal();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<ushort[]> ReadHoldingRegistersAsync(
        byte slaveId,
        ushort startAddress,
        ushort numberOfPoints,
        CancellationToken cancellationToken = default)
    {
        // NModbus 3.0.x 的异步读取接口不支持 CancellationToken（内部为阻塞读），
        // 这里的取消在进入 IO / 等待独占锁前生效；在途读取由读写超时上限兜底（默认 300 ms）。
        cancellationToken.ThrowIfCancellationRequested();
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            return await _master!.ReadHoldingRegistersAsync(slaveId, startAddress, numberOfPoints).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            CloseInternal();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool[]> ReadCoilsAsync(
        byte slaveId,
        ushort startAddress,
        ushort numberOfPoints,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            return await _master!.ReadCoilsAsync(slaveId, startAddress, numberOfPoints).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            CloseInternal();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task WriteSingleRegisterAsync(
        byte slaveId,
        ushort registerAddress,
        ushort value,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            await _master!.WriteSingleRegisterAsync(slaveId, registerAddress, value).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            CloseInternal();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static bool IsTransportFailure(Exception ex) =>
        ex is IOException or SocketException or ObjectDisposedException or TimeoutException;

    private void EnsureConnected()
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("PLC Modbus TCP 尚未连接。");
        }
    }

    private void CloseInternal()
    {
        _master?.Dispose();
        _master = null;
        _tcpClient?.Dispose();
        _tcpClient = null;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _ioLock.Dispose();
    }
}
