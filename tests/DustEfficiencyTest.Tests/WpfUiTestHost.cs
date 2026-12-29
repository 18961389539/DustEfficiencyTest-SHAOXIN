using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using DustEfficiencyTest.Core.Storage;
using DustEfficiencyTest.Wpf;

namespace DustEfficiencyTest.Tests;

/// <summary>
/// 在专用 STA 线程上共享唯一的 WPF <see cref="App"/> 实例（加载 App.xaml 资源），
/// 供多个界面冒烟测试复用，避免同一 AppDomain 重复创建 Application 或跨线程访问失效的 Dispatcher。
/// </summary>
internal static class WpfUiTestHost
{
    private static string? _testDataDirectory;

    static WpfUiTestHost()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupTestDataDirectory();
    }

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
        // App 启动时可能触发 LOCALAPPDATA 初始化与数据迁移，测试进程重定向到临时目录，避免污染真实用户数据。
        _testDataDirectory = Path.Combine(Path.GetTempPath(), $"DustEffUiTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDirectory);
        Environment.SetEnvironmentVariable(
            AppStoragePaths.DataDirectoryOverrideEnvironmentVariable,
            _testDataDirectory);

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

    private static void CleanupTestDataDirectory()
    {
        Environment.SetEnvironmentVariable(AppStoragePaths.DataDirectoryOverrideEnvironmentVariable, null);
        if (string.IsNullOrWhiteSpace(_testDataDirectory) || !Directory.Exists(_testDataDirectory))
        {
            return;
        }

        try
        {
            Directory.Delete(_testDataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
