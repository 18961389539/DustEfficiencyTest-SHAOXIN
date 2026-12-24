using System.IO;
using System.Windows;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using DustEfficiencyTest.Wpf.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DustEfficiencyTest.Wpf;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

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

        base.OnExit(e);
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dust_efficiency_test.db");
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
    }
}


