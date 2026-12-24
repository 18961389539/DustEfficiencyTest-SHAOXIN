using DustEfficiencyTest.Wpf.Services;

namespace DustEfficiencyTest.Tests;

public class SingleInstanceGuardTests
{
    [Fact]
    public async Task SingleInstanceGuard_AllowsOnlyOneOwner_AndSignalsActivation()
    {
        var (mutexName, eventName) = CreateUniqueNames();
        using var first = new SingleInstanceGuard(mutexName, eventName);
        var activation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.ActivationRequested += (_, _) => activation.TrySetResult(true);

        Assert.True(first.TryAcquire());
        Assert.True(first.IsFirstInstance);

        using var second = new SingleInstanceGuard(mutexName, eventName);
        Assert.False(second.TryAcquire());
        Assert.False(second.IsFirstInstance);

        var completed = await Task.WhenAny(activation.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(activation.Task, completed);
        Assert.True(await activation.Task);

        first.Dispose();
        using var third = new SingleInstanceGuard(mutexName, eventName);
        Assert.True(third.TryAcquire());
    }

    [Fact]
    public void SingleInstanceGuard_DisposeReleasesOwnership_AndSignalWithoutOwnerReturnsFalse()
    {
        var (mutexName, eventName) = CreateUniqueNames();
        var guard = new SingleInstanceGuard(mutexName, eventName);
        Assert.True(guard.TryAcquire());

        guard.Dispose();
        Assert.False(guard.SignalExistingInstance());

        using var next = new SingleInstanceGuard(mutexName, eventName);
        Assert.True(next.TryAcquire());
    }

    private static (string MutexName, string EventName) CreateUniqueNames()
    {
        var suffix = Guid.NewGuid().ToString("N");
        return ($"Local\\DustEfficiencyTest_TestMutex_{suffix}", $"Local\\DustEfficiencyTest_TestEvent_{suffix}");
    }
}
