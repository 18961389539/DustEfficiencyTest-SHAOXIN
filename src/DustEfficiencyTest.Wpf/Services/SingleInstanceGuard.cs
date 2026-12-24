using System.Threading;

namespace DustEfficiencyTest.Wpf.Services;

/// <summary>
/// 保证同一用户会话中只运行一个程序实例；重复启动时通知已有实例激活其窗口。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string DefaultMutexName = "Local\\DustEfficiencyTest_SHAOXIN_SingleInstance";
    private const string DefaultActivationEventName = "Local\\DustEfficiencyTest_SHAOXIN_Activate";

    private readonly string _mutexName;
    private readonly string _activationEventName;
    private Mutex? _mutex;
    private EventWaitHandle? _activationEvent;
    private CancellationTokenSource? _cts;
    private Task? _listener;
    private bool _disposed;

    public SingleInstanceGuard(string? mutexName = null, string? activationEventName = null)
    {
        _mutexName = mutexName ?? DefaultMutexName;
        _activationEventName = activationEventName ?? DefaultActivationEventName;
    }

    /// <summary>已有实例收到再次启动请求时触发（在后台监听线程上）。</summary>
    public event EventHandler? ActivationRequested;

    public bool IsFirstInstance { get; private set; }

    /// <summary>
    /// 尝试成为唯一实例。若已有实例在运行，则发信号请求其激活窗口并返回 false。
    /// </summary>
    public bool TryAcquire()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Mutex? mutex = null;
        bool createdNew;
        try
        {
            mutex = new Mutex(initiallyOwned: true, _mutexName, out createdNew);
        }
        catch (AbandonedMutexException ex)
        {
            // 上一个实例异常退出遗留了互斥体，此时本实例已获得所有权，视为首次启动
            mutex = ex.Mutex ?? new Mutex(initiallyOwned: false, _mutexName);
            createdNew = true;
        }

        if (!createdNew)
        {
            mutex.Dispose();
            SignalExistingInstance();
            IsFirstInstance = false;
            return false;
        }

        _mutex = mutex;
        IsFirstInstance = true;

        try
        {
            _activationEvent = new EventWaitHandle(
                initialState: false,
                EventResetMode.AutoReset,
                _activationEventName,
                out _);
        }
        catch (Exception)
        {
            // 事件创建失败不影响单实例约束，仅失去自动激活已有窗口的能力
            return true;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _listener = Task.Run(() => ListenForActivation(token), token);
        return true;
    }

    /// <summary>向已运行的实例发送激活请求。</summary>
    public bool SignalExistingInstance()
    {
        try
        {
            using var evt = EventWaitHandle.OpenExisting(_activationEventName);
            evt.Set();
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ListenForActivation(CancellationToken token)
    {
        var evt = _activationEvent;
        if (evt is null)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                evt.WaitOne();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (AbandonedMutexException)
            {
                // 忽略异常释放状态，继续监听
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            ActivationRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts?.Cancel();
        try
        {
            _activationEvent?.Set();
        }
        catch (ObjectDisposedException)
        {
            // 已被释放
        }

        try
        {
            _listener?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 监听线程异常不影响退出
        }

        _cts?.Dispose();
        _activationEvent?.Dispose();

        if (_mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 当前线程不持有所有权时忽略
            }
            catch (ObjectDisposedException)
            {
                // 已被释放
            }

            _mutex.Dispose();
            _mutex = null;
        }
    }
}
