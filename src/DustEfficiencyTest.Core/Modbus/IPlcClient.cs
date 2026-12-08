namespace DustEfficiencyTest.Core.Modbus;

public interface IPlcClient : IAsyncDisposable
{
    bool IsConnected { get; }
    Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default);
    Task DisconnectAsync();
    Task<ushort[]> ReadHoldingRegistersAsync(byte slaveId, ushort startAddress, ushort numberOfPoints, CancellationToken cancellationToken = default);
    Task<bool[]> ReadCoilsAsync(byte slaveId, ushort startAddress, ushort numberOfPoints, CancellationToken cancellationToken = default);
    Task WriteSingleRegisterAsync(byte slaveId, ushort registerAddress, ushort value, CancellationToken cancellationToken = default);
}
