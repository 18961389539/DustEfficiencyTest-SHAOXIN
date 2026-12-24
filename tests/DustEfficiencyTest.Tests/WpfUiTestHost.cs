using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using DustEfficiencyTest.Wpf;

namespace DustEfficiencyTest.Tests;

/// <summary>
/// 在专用 STA 线程上共享唯一的 WPF <see cref="App"/> 实例（加载 App.xaml 资源），
/// 供多个界面冒烟测试复用，避免同一 AppDomain 重复创建 Application 或跨线程访问失效的 Dispatcher。
/// </summary>
internal static class WpfUiTestHost
{
    private static readonly Lazy<Dispatcher> UiDispatcher =
        new(StartUiThread, LazyThreadSafetyMode.ExecutionAndPublication);

    public static void Run(Action action)
    {
        var dispatcher = UiDispatcher.Value;
        ExceptionDispatchInfo? captured = null;
        dispatcher.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
        });
        captured?.Throw();
    }

    private static Dispatcher StartUiThread()
    {
        using var ready = new ManualResetEventSlim(false);
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            var app = new App();
            app.InitializeComponent();
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "WpfUiTestHost"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    }
}
