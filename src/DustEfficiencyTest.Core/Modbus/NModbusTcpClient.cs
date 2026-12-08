using System.Net.Sockets;
using NModbus;

namespace DustEfficiencyTest.Core.Modbus;

public sealed class NModbusTcpClient : IPlcClient
{
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly ModbusFactory _factory = new();
    private TcpClient? _tcpClient;
    private IModbusMaster? _master;

    public bool IsConnected => _tcpClient is { Connected: true } && _master is not null;

    public async Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CloseInternal();

            var tcp = new TcpClient
            {
                ReceiveTimeout = 2000,
                SendTimeout = 2000,
                NoDelay = true
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(ipAddress, port, timeoutCts.Token).ConfigureAwait(false);

            _tcpClient = tcp;
            _master = _factory.CreateMaster(tcp);
            _master.Transport.ReadTimeout = 2000;
            _master.Transport.WriteTimeout = 2000;
            _master.Transport.Retries = 1;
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
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            return await _master!.ReadHoldingRegistersAsync(slaveId, startAddress, numberOfPoints).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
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
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            return await _master!.ReadCoilsAsync(slaveId, startAddress, numberOfPoints).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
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
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            await _master!.WriteSingleRegisterAsync(slaveId, registerAddress, value).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            CloseInternal();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
    }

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
