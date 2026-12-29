using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Core.Storage;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Data.Storage;
using DustEfficiencyTest.Wpf.Services;
using DustEfficiencyTest.Wpf.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DustEfficiencyTest.Wpf;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private SingleInstanceGuard? _singleInstanceGuard;
    private CancellationTokenSource? _backupCts;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;

        _singleInstanceGuard = new SingleInstanceGuard();
        _singleInstanceGuard.ActivationRequested += OnActivationRequested;
        if (!_singleInstanceGuard.TryAcquire())
        {
            // 已有实例在运行，激活其窗口后直接退出当前进程
            Shutdown(0);
            return;
        }

        var deviceBinding = DeviceBindingGuard.ValidateCurrentDevice();
        if (!deviceBinding.IsValid)
        {
            var deviceText = string.IsNullOrWhiteSpace(deviceBinding.CurrentDeviceId)
                ? string.Empty
                : $"\n当前设备标识：{deviceBinding.CurrentDeviceId}";
            MessageBox.Show(
                $"本程序仅允许在已授权的设备上运行。\n{deviceBinding.Message}{deviceText}",
                "设备验证失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        try
        {
            LocalDataMigration.MigrateLegacyData(AppContext.BaseDirectory);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"旧配置迁移失败: {ex.Message}", "初始化错误", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();
        StartPeriodicBackup();

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
        mainWindow.DataContext = mainViewModel;
        mainWindow.Show();

        try
        {
            await mainViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"数据库或系统初始化失败: {ex.Message}", "初始化错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_serviceProvider is not null)
        {
            var vm = _serviceProvider.GetService<MainViewModel>();
            if (vm is not null)
            {
                await vm.DisposeAsync();
            }

            await _serviceProvider.DisposeAsync();
        }

        _backupCts?.Cancel();
        _backupCts?.Dispose();
        _backupCts = null;

        if (_singleInstanceGuard is not null)
        {
            _singleInstanceGuard.ActivationRequested -= OnActivationRequested;
            _singleInstanceGuard.Dispose();
            _singleInstanceGuard = null;
        }

        base.OnExit(e);
    }

    private void StartPeriodicBackup()
    {
        _backupCts = new CancellationTokenSource();
        var token = _backupCts.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    var layout = AppStoragePaths.Default;
                    DatabaseBackupService.BackupDatabase(
                        layout.DatabasePath,
                        layout.DatabaseBackupsDirectory,
                        "periodic");
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
            catch (Exception)
            {
                // 周期备份失败不应影响主程序运行；下次 tick 会继续尝试
            }
        }, token);
    }

    private void OnActivationRequested(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(ActivateMainWindow);
    }

    private void ActivateMainWindow()
    {
        var window = Windows.OfType<Window>().FirstOrDefault(item => item == MainWindow)
                     ?? Windows.OfType<Window>().FirstOrDefault(item => item.IsVisible);
        if (window is null)
        {
            return;
        }

        try
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            if (!window.IsVisible)
            {
                window.Show();
            }

            window.Activate();

            var handle = new WindowInteropHelper(window).EnsureHandle();
            NativeMethods.ShowWindow(handle, SW_RESTORE);
            NativeMethods.SetForegroundWindow(handle);
        }
        catch (InvalidOperationException)
        {
            // 窗口正在关闭，忽略本次激活
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        TryWriteCrashLog("DispatcherUnhandledException", e.Exception);
        MessageBox.Show(
            $"程序运行时发生错误：\n{e.Exception.Message}\n\n错误详情已写入 logs 目录。",
            "运行错误",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        // 已记录并提示，避免窗口操作直接导致整个程序闪退
        e.Handled = true;
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            TryWriteCrashLog("AppDomainUnhandledException", ex);
        }
    }

    private static void TryWriteCrashLog(string source, Exception exception)
    {
        try
        {
            var logDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
            Directory.CreateDirectory(logDirectory);
            var logFile = Path.Combine(logDirectory, $"crash-{DateTime.Now:yyyyMMdd}.log");
            var builder = new StringBuilder();
            builder.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {source}");
            builder.AppendLine(exception.ToString());
            builder.AppendLine(new string('-', 80));
            File.AppendAllText(logFile, builder.ToString(), Encoding.UTF8);
        }
        catch
        {
            // 写日志失败时不再抛出新的异常
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        var dbPath = AppStoragePaths.Default.DatabasePath;
        services.AddDbContextFactory<AppDbContext>(options =>
            options.UseSqlite($"Data Source={dbPath}"));

        services.AddSingleton<ITestDataRepository, TestDataRepository>();
        services.AddSingleton<Func<bool, IPlcClient>>(_ =>
            useSimulator => useSimulator ? new SimulatedPlcClient() : new NModbusTcpClient());
        services.AddSingleton<DataAcquisitionService>();
        services.AddSingleton<IScaleReader, SerialScaleReader>();
        services.AddSingleton<DataExportService>();
        services.AddSingleton<IDialogService, WpfDialogService>();
        services.AddSingleton<IDispatcherService, WpfDispatcherService>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        services.AddTransient<HistoryViewModel>();
        services.AddTransient<HistoryWindow>();
        services.AddTransient<Func<HistoryWindow>>(sp => () => sp.GetRequiredService<HistoryWindow>());
    }

    private const int SW_RESTORE = 9;

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}


