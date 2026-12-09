namespace DustEfficiencyTest.Core.Services;

public sealed class ScaleWeightReceivedEventArgs(
    float weight,
    DateTime receivedAt,
    string portName) : EventArgs
{
    public float Weight { get; } = weight;
    public DateTime ReceivedAt { get; } = receivedAt;
    public string PortName { get; } = portName;
}

public interface IScaleReader : IAsyncDisposable
{
    bool IsConnected { get; }
    string? ActivePortName { get; }
    float? LatestWeight { get; }
    event EventHandler<ScaleWeightReceivedEventArgs>? WeightReceived;
    event EventHandler<string>? ErrorOccurred;
    Task ConnectAsync(
        string? portName,
        int baudRate,
        CancellationToken cancellationToken = default);
    Task DisconnectAsync();
    Task<float> ReadWeightAsync(
        int captureMilliseconds,
        CancellationToken cancellationToken = default);
}
